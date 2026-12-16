"""Two-person, screen-space pose tracking for the embedded player."""
from dataclasses import dataclass
from itertools import cycle
from math import dist, hypot, isfinite
import time

import cv2
import mediapipe as mp
from capture import DesktopCapture
from tracking import (FULL_MODEL, MODEL, landmark_points, pose_image,
                      search_regions, torso_anchors, vision)


@dataclass(frozen=True)
class Pose:
    joints: tuple
    hips: tuple
    shoulders: tuple
    scale: float
    hip_proxy: bool = False
    shoulder_proxy: bool = False

    @staticmethod
    def from_joints(points):
        if len(points) != 33 or not all(isfinite(v) for p in points for v in p):
            return None
        anchors = torso_anchors(points)
        if not anchors:
            return None
        hips, shoulders, one_hip, one_shoulder = anchors
        scale = dist(hips, shoulders)
        if not one_shoulder:
            scale = max(scale, dist(points[11][:2], points[12][:2]))
        return Pose(tuple(points), hips, shoulders, scale, one_hip, one_shoulder) if scale >= 25 else None


def poses(result, rect, turn=0, pad=0):
    found = []
    for landmarks in result.pose_landmarks:
        p = Pose.from_joints(landmark_points(landmarks, rect, turn, pad))
        if p:
            found.append(p)
    return found


def cost(old, new):
    # Match anchors and limb positions, independently of detection order.
    s = max(old.scale, new.scale)
    if min(old.scale, new.scale) < .60*s:
        return 99.
    hip = dist(old.hips, new.hips)/s
    shoulder = dist(old.shoulders, new.shoulders)/s
    if hip > .65 or shoulder > .8:
        return 99.
    limb = [min(1., dist(a[:2], b[:2])/s) for i in (0, 13, 14, 25, 26)
            for a, b in [(old.joints[i], new.joints[i])] if min(a[2], b[2]) >= .6]
    return .55*hip + .35*shoulder + .10*sum(limb)/max(1, len(limb))


class DuoLock:
    def __init__(self):
        self.pair = None
        self.last = -1.
        self.thumb = None

    def update(self, detected, now, thumb=None):
        def reject(state):
            self.pair = None
            return {"duo": (), "match": state}

        if self.pair and (now-self.last > .20 or
                          (thumb is not None and self.thumb is not None and
                           cv2.absdiff(thumb, self.thumb).mean() > 56)):
            return reject("changed")
        if len(detected) != 2:
            if len(detected) > 2:
                return reject("ambiguous")
            # Keep identity for a short miss, but never emit extrapolated positions.
            return {"duo": (), "match": "hold" if self.pair else "search"}
        a, b = detected
        scale = min(a.scale, b.scale)
        gap = dist(a.hips, b.hips)
        # A cropped torso can produce a second pose pointing the other way.
        center_gap = hypot(*(a.hips[i]+a.shoulders[i]-b.hips[i]-b.shoulders[i] for i in (0, 1)))*.5
        opposed = sum((a.hips[i]-a.shoulders[i])*(b.hips[i]-b.shoulders[i]) for i in (0, 1)) < 0
        if (gap < 7. or
                (opposed and center_gap < .36*max(a.scale, b.scale)) or
                (gap < .38*scale and dist(a.shoulders, b.shoulders) < .40*scale)):
            return reject("overlap")
        if self.pair is None:
            a, b = sorted(detected, key=lambda p: p.hips)
        else:
            pa, pb = self.pair
            direct = cost(pa, a)+cost(pb, b)
            swapped = cost(pa, b)+cost(pb, a)
            if min(direct, swapped) >= 1.05:
                return reject("changed")
            if abs(direct-swapped) < .15:
                return reject("ambiguous")
            if swapped < direct:
                a, b = b, a
            for old, new in ((pa, a), (pb, b)):
                if old.hip_proxy != new.hip_proxy and dist(old.hips, new.hips) > max(10, .16*old.scale):
                    return reject("changed")
            dx, dy = (a.hips[k]-b.hips[k]-pa.hips[k]+pb.hips[k] for k in range(2))
            if hypot(dx, dy) > max(35, .55*max(a.scale, b.scale)):
                return reject("changed")
        self.pair, self.last, self.thumb = (a, b), now, thumb
        return {"duo": self.pair, "match": "duo"}


def _model(data, mode):
    return vision.PoseLandmarker.create_from_options(vision.PoseLandmarkerOptions(
        base_options=mp.tasks.BaseOptions(model_asset_buffer=data), running_mode=mode,
        num_poses=2, output_segmentation_masks=False))


def _crop(pair, screen):
    # The gap between two people is not a body length. Keep a separate margin
    # around each side of the visible group instead of magnifying the gap.
    visible = [p for pose in pair for p in pose.joints if p[2] >= .5]
    margin = max(54, .68*max(p.scale for p in pair))
    rect = list(screen)
    for j in (0, 1):
        lower = min(p[j] for p in visible)
        upper = max(p[j] for p in visible)
        size = min(screen[j+2]-screen[j], max(320, round(upper-lower+2*margin)))
        rect[j] = max(screen[j], min(screen[j+2]-size, round((lower+upper-size)*.5)))
        rect[j+2] = rect[j]+size
    return tuple(rect)


def _needs_reframe(pair, rect):
    for p in pair:
        for x, y in (p.shoulders, p.hips):
            if min(x-rect[0], y-rect[1], rect[2]-x, rect[3]-y) < .52*p.scale:
                return True
    return False


NORMAL = (0, False, None)
VIEWS = (NORMAL, (0, True, None), (1, False, None), (3, False, None),
         (2, False, None), (0, True, "x"), (0, True, "y"))


def _regions(rect, axis, previous):
    if axis is None:
        return (rect,)
    j = 0 if axis == "x" else 1
    low, high = rect[j], rect[j+2]
    split = (low+high)//2
    if previous:
        centers = [(p.shoulders[j]+p.hips[j])*.5 for p in previous]
        split = round(sum(centers)*.5)
    if min(split-low, high-split) < 45:
        return ()
    first, second = list(rect), list(rect)
    first[j+2] = second[j] = split
    return tuple(first), tuple(second)


def _read_view(model, rgb, rect, view, previous=None, timestamp=None):
    turn, border, axis = view
    detected = []
    for region in _regions(rect, axis, previous):
        x, y, r, b = region
        crop = rgb[y-rect[1]:b-rect[1], x-rect[0]:r-rect[0]]
        image, pad = pose_image(crop, 960 if timestamp is None else 800, turn, border)
        result = model.detect(image) if timestamp is None else model.detect_for_video(image, timestamp)
        found = poses(result, region, turn, pad)
        if axis is not None:
            # Never turn two crops of one torso into an independently moving pair.
            if len(found) != 1:
                return []
            p = found[0]
            head = p.joints[0]
            if (head[2] < .75 or not .30 < dist(head[:2], p.shoulders)/p.scale < 1.0 or
                    max(p.joints[i][2] for i in (13, 14, 25, 26)) < .80):
                return []
            j = 0 if axis == "x" else 1
            seam = region[j] if detected else region[j+2]
            if min(abs(p.hips[j]-seam), abs(p.shoulders[j]-seam)) < .16*p.scale:
                return []
        detected.extend(found)
    if axis is not None and len(detected) == 2:
        a, b = detected
        if (min(a.scale, b.scale) < .6*max(a.scale, b.scale) or
                max(dist(a.hips, b.hips), dist(a.shoulders, b.shoulders)) < .84*max(a.scale, b.scale)):
            return []
    return detected


def search_frame(model, rgb, rect, *, previous=None, views=VIEWS, stop=None):
    state = "search"
    full = []
    for view in views:
        if stop and stop.is_set():
            break
        detected = _read_view(model, rgb, rect, view, previous)
        if view[2] is None:
            full.extend(detected)
        elif not previous and detected:
            # At least one torso must also exist in an unsplit view. Do not
            # accept a second "head" at a known ankle of the first skeleton.
            if not any(cost(old, p) < .31 for old in full for p in detected):
                continue
            if any(j[2] > .65 and dist(j[:2], p.joints[0][:2]) < .30*old.scale
                   for old in full for j in old.joints[27:29] for p in detected):
                continue
        if len(detected) == 1 and state == "search":
            state = "single"
        if len(detected) != 2:
            continue
        sample = DuoLock().update(detected, 0.)
        if sample["duo"]:
            sample["view"] = view
            return sample
        state = sample["match"]
    return {"duo": (), "match": state, "candidate": full[0] if state == "single" and full else None}


def _follow(source, screen, rect, initial, data, stop, publish, detector):
    view = initial["view"]
    original = rect
    focus = _crop(initial["duo"], screen)
    if max(rect[2]-rect[0], rect[3]-rect[1]) > 1.35*max(focus[2]-focus[0], focus[3]-focus[1]):
        rect = focus
    lock = DuoLock()
    timestamp = -1
    retry = 0
    with _model(data, vision.RunningMode.VIDEO) as tracker:
        while not stop.is_set():
            start = time.perf_counter()
            rgb, backend = source.read(rect, screen)
            timestamp = max(timestamp+1, int(start*1000))
            if view[2] is None:
                detected = _read_view(tracker, rgb, rect, view, timestamp=timestamp)
            else:
                detected = _read_view(detector, rgb, rect, view, lock.pair or initial["duo"])
            if len(detected) < 2 or DuoLock().update(detected, 0.)["match"] == "overlap":
                # Retry on the same captured pixels. Never associate observations
                # from separate timestamps. Limit retries to keep frames fresh.
                alternatives = [v for v in VIEWS if v != view]
                if lock.pair:
                    alternatives = [alternatives[(retry+i) % len(alternatives)] for i in range(2)]
                    if view[2] is None:
                        alternatives.insert(0, view)
                    retry += 2
                else:
                    alternatives.insert(0, view)
                result = search_frame(detector, rgb, rect, previous=lock.pair or initial["duo"],
                                      views=alternatives, stop=stop)
                if result["duo"]:
                    detected = result["duo"]
                    view = result["view"]
                elif not lock.pair and rect != original:
                    rect = original
                    continue
            thumb = cv2.resize(rgb, (32, 20), interpolation=cv2.INTER_AREA)
            sample = lock.update(detected, start, thumb)
            if len(detected) == 1:
                sample["candidate"] = detected[0]
            sample["view"] = view
            publish(sample, backend, start)
            if lock.pair is None:
                return rect
            if sample["duo"] and _needs_reframe(lock.pair, rect):
                target = _crop(lock.pair, screen)
                if max(abs(x-y) for x, y in zip(rect, target)) > .1*min(rect[2]-rect[0], rect[3]-rect[1]):
                    rect = target
                    lock.thumb = None
            stop.wait(max(0, 1/60-(time.perf_counter()-start)))


def track_duo(stop, publish):
    cv2.setNumThreads(2)
    full = FULL_MODEL.read_bytes()
    with DesktopCapture() as source, _model(MODEL.read_bytes(), vision.RunningMode.IMAGE) as detector:
        regions = search_regions(source.screens)
        retry_region = None
        for step, (screen, rect) in enumerate(cycle(regions)):
            if stop.is_set():
                return
            retry = retry_region is not None
            if retry:
                screen, rect = retry_region
                retry_region = None
            start = time.perf_counter()
            rgb, backend = source.read(rect, screen)
            # Full searches on each monitor. Cycle backup views on small tiles.
            alternates = len(VIEWS)-1
            sweep, tile = divmod(step, len(regions))
            alt = (tile+sweep) % alternates
            views = VIEWS if screen == rect or retry else (NORMAL, VIEWS[1+alt])
            sample = search_frame(detector, rgb, rect, views=views, stop=stop)
            if len(views) < len(VIEWS) and sample["match"] in ("single", "overlap"):
                sample = search_frame(detector, rgb, rect, stop=stop)
            if sample["duo"]:
                # Do not mix low-resolution search detections into the motion window.
                last = _follow(source, screen, rect, sample, full, stop, publish, detector)
                if last is not None and not retry:
                    retry_region = (screen, last)
            else:
                publish(sample, backend, start)
                stop.wait(max(0, 1/20-(time.perf_counter()-start)))
