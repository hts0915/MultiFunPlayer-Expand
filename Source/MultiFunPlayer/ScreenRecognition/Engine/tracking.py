import hashlib
import math
import time
from itertools import cycle
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor

import cv2
import mediapipe as mp

from capture import DesktopCapture
from body_parts import PartSegmenter, PartTracker
from contours import ContourTracker, RegionDetector
from hands import follow_pixels, HandDetectors, refine_hands


MODEL = Path(__file__).resolve().parent / "models" / "pose_landmarker_lite.task"
MODEL_HASH = "59929e1d1ee95287735ddd833b19cf4ac46d29bc7afddbbf6753c459690d574a"
FULL_MODEL = MODEL.with_name("pose_landmarker_full.task")
vision = mp.tasks.vision


def make_tracker(data, mode, *, masks=True):
    return vision.PoseLandmarker.create_from_options(vision.PoseLandmarkerOptions(
        base_options=mp.tasks.BaseOptions(model_asset_buffer=data), running_mode=mode, num_poses=1,
        output_segmentation_masks=masks and mode == vision.RunningMode.VIDEO))


def spans(start, end, limit):
    size = min(limit, end-start)
    steps = math.ceil((end-start-size) / (size * 0.75))
    if steps == 0:
        return [(start, end)]
    offsets = [start + round(i*(end-start-size)/steps) for i in range(steps+1)]
    return [(offset, offset+size) for offset in offsets]


def search_regions(screens):
    # Look on every whole display first, then zoom in on overlapping tiles.
    regions = [(screen, screen) for screen in screens]
    for screen in screens:
        left, top, right, bottom = screen
        for y, b in spans(top, bottom, 800):
            for x, r in spans(left, right, 960):
                if (x, y, r, b) != screen:
                    regions.append((screen, (x, y, r, b)))
    return regions


def focus_region(points, screen):
    visible = [(x, y) for x, y, score in points if score >= 0.5]
    if len(visible) < 2:
        return screen
    xs, ys = zip(*visible)
    left, top, right, bottom = screen
    size = max(320, round(1.9 * max(max(xs)-min(xs), max(ys)-min(ys))))
    w, h = min(size, right-left), min(size, bottom-top)
    x = max(left, min(right-w, round((min(xs)+max(xs)-w)/2)))
    y = max(top, min(bottom-h, round((min(ys)+max(ys)-h)/2)))
    return x, y, x+w, y+h


def model_image(rgb, limit=960):
    h, w = rgb.shape[:2]
    if max(w, h) > limit:
        scale = limit / max(w, h)
        rgb = cv2.resize(rgb, (max(1, round(w*scale)), max(1, round(h*scale))),
                         interpolation=cv2.INTER_LINEAR)
    return mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)


def landmark_points(landmarks, rect, turn=0, pad=0):
    """Undo input-only rotation and border padding before using desktop pixels."""
    left, top, right, bottom = rect
    result = []
    for j in landmarks:
        u, v = j.x, j.y
        if turn == 1:
            u, v = 1-v, u
        elif turn == 2:
            u, v = 1-u, 1-v
        elif turn == 3:
            u, v = v, 1-u
        x = left-pad+u*(right-left+2*pad)
        y = top-pad+v*(bottom-top+2*pad)
        score = min(j.visibility, j.presence) if left <= x < right and top <= y < bottom else 0.
        result.append((x, y, score))
    return result


def pose_image(rgb, limit, turn=0, border=False):
    # Add context at the crop edge for foreshortened and partial figures.
    pad = round(.12*max(rgb.shape[:2])) if border else 0
    if pad:
        rgb = cv2.copyMakeBorder(rgb, pad, pad, pad, pad, cv2.BORDER_CONSTANT, value=(128, 128, 128))
    if turn:
        rgb = cv2.rotate(rgb, (None, cv2.ROTATE_90_COUNTERCLOCKWISE,
                                cv2.ROTATE_180, cv2.ROTATE_90_CLOCKWISE)[turn])
    return model_image(rgb, limit), pad


def torso_anchors(points):
    """Use a near-side joint only when the same visible side and limb support it."""
    paired_hip = min(points[23][2], points[24][2]) >= .62
    paired_shoulder = min(points[11][2], points[12][2]) >= .40
    if not paired_hip or not paired_shoulder:
        near = max((0, 1), key=lambda i: min(points[11+i][2], points[23+i][2]))
        hip, shoulder = points[23+near], points[11+near]
        if hip[2] < .74 or shoulder[2] < .68:
            return None
        length = math.dist(hip[:2], shoulder[:2])
        if length < 25:
            return None
        # Require profile geometry or occlusion on the same far side. A lone
        # weak hip on a broad frontal pose is not a reliable pelvis estimate.
        narrow = (math.dist(points[11][:2], points[12][:2]) < .28*length or
                  math.dist(points[23][:2], points[24][:2]) < .22*length)
        if not narrow and (paired_hip or paired_shoulder):
            return None
        supported = any(points[i][2] >= .55 and .20*length < math.dist(p[:2], points[i][:2]) < 1.65*length
                        for i, p in ((25+near, hip), (13+near, shoulder), (0, shoulder)))
        if not supported:
            return None

    def center(i, paired):
        if not paired:
            return points[i+near][:2]
        return tuple((points[i][k]+points[i+1][k])*.5 for k in (0, 1))
    return center(23, paired_hip), center(11, paired_shoulder), not paired_hip, not paired_shoulder


def desktop_points(result, rect, turn=0, pad=0):
    if not result.pose_landmarks:
        return None
    return landmark_points(result.pose_landmarks[0], rect, turn, pad)


def follow_person(data, source, screen, points, stop, publish, hand_model, region_detector, segmenter,
                  turn=0, border=False):
    rect = focus_region(points, screen)
    contours = ContourTracker(region_detector)
    parts = PartTracker(segmenter)
    # Start a fresh temporal track when a person is (re)acquired.
    with (make_tracker(data, vision.RunningMode.VIDEO) as tracker, HandDetectors(hand_model) as hand_detector,
          ThreadPoolExecutor(max_workers=3) as worker):
        previous_ms = -1
        pending = None
        submitted = -1.0
        observations = {}
        previous_body = points
        while not stop.is_set():
            start = time.perf_counter()
            rgb, backend = source.read(rect, screen)
            timestamp = max(previous_ms + 1, int(start * 1000))
            previous_ms = timestamp
            # Limit the per-frame mask cost. Hand and contour refinement use the original RGB.
            image, pad = pose_image(rgb, 640, turn, border)
            result = tracker.detect_for_video(image, timestamp)
            points = desktop_points(result, rect, turn, pad)
            if not points:
                publish(None, backend, start)
                return
            if pending is not None and pending.done():
                # A single missed detection must not erase the other hand's measurement.
                for hand in pending.result():
                    observations[hand.index] = (submitted, hand)
                pending = None
            details = {}
            for index, (measured_at, hand) in list(observations.items()):
                if start-measured_at > 0.18:
                    del observations[index]
                    continue
                joints = follow_pixels(hand, rgb, rect, points)
                if joints is not None:
                    details[index] = joints
            if len(details) == 2:
                overlap = 0.25*min(hand.reach for _, hand in observations.values())
                if math.dist(details[15][0], details[16][0]) < overlap:
                    # The hands crossed: don't display two skeletons on the same palm.
                    discard = min(details, key=lambda i: (observations[i][0],
                                  -math.dist(details[i][0], points[i][:2])))
                    del details[discard]
            if pending is None:
                motion = {i: (points[i][0]-previous_body[i][0], points[i][1]-previous_body[i][1])
                          for i in (15,16) if min(points[i][2], previous_body[i][2]) >= 0.28}
                recent = {i: hand for i, (_, hand) in observations.items()}
                pending = worker.submit(refine_hands, hand_detector, rgb, rect, points, motion,
                                        details, recent, timestamp)
                submitted = start
            mask = result.segmentation_masks[0].numpy_view() if result.segmentation_masks else None
            if mask is not None and (turn or pad):
                if turn:
                    mask = np.ascontiguousarray(np.rot90(mask, -turn))
                if pad:
                    h, w = mask.shape[:2]
                    dx = round(w*pad/(rgb.shape[1]+2*pad))
                    dy = round(h*pad/(rgb.shape[0]+2*pad))
                    mask = np.ascontiguousarray(mask[dy:h-dy, dx:w-dx])
            outlines = contours.update(worker, rgb, rect, points, mask, start)
            outlines.extend(parts.update(worker, rgb, rect, points, mask, start))
            publish(points, backend, start, details, outlines)
            previous_body = points
            target = focus_region(points, screen)
            # Keep a stable crop for small movements, reframe before limbs reach its edges.
            if any(abs(a-b) > min(rect[2]-rect[0], rect[3]-rect[1])*0.10 for a, b in zip(target, rect)):
                rect = target
            stop.wait(max(0, 1 / 60 - (time.perf_counter() - start)))


def track(stop, publish, *, skeleton=False):
    # Leave CPU time for the pose and hand workers while the detector runs.
    cv2.setNumThreads(2)
    if skeleton:
        from skeleton_tracking import follow_skeleton
    else:
        region_detector = RegionDetector()
        segmenter = PartSegmenter()
        hand_model = MODEL.with_name("hand_landmarker.task").read_bytes()
    data = MODEL.read_bytes()
    tracking_data = FULL_MODEL.read_bytes()
    if hashlib.sha256(data).hexdigest() != MODEL_HASH:
        raise ValueError("姿态模型文件损坏，请重新获取模型文件。")
    with DesktopCapture() as source, make_tracker(data, vision.RunningMode.IMAGE) as detector:
        regions = search_regions(source.screens)
        for step, (screen, rect) in enumerate(cycle(regions)):
            if stop.is_set():
                return
            start = time.perf_counter()
            rgb, backend = source.read(rect, screen)
            views = [(0, False)]
            if screen == rect:
                views += [(0, True), (1, False), (3, False), (2, False)]
            else:
                sweep, tile = divmod(step, len(regions))
                views.append(((1, 3, 2, 0)[(tile+sweep) % 4], True))
            for turn, border in views:
                if stop.is_set():
                    return
                image, pad = pose_image(rgb, 960, turn, border)
                points = desktop_points(detector.detect(image), rect, turn, pad)
                if points:
                    break
            # The search detector is only a proposal in skeleton mode. Do not
            # mix its unverified pose into the full model's control stream.
            if not skeleton or not points:
                publish(points, backend, start)
            if points and skeleton:
                follow_skeleton(tracking_data, source, screen, points, stop, publish, turn, border)
            elif points:
                follow_person(tracking_data, source, screen, points, stop, publish, hand_model,
                              region_detector, segmenter, turn, border)
            else:
                stop.wait(max(0, 1 / 25 - (time.perf_counter() - start)))
