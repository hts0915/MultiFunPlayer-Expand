"""Refine visible pose wrists using the original screen pixels."""
from dataclasses import dataclass
from math import dist
from contextlib import ExitStack

import cv2
import mediapipe as mp
import numpy as np


class HandDetectors(ExitStack):
    """Give each hand its own temporal model for the duration of one body track."""
    def __init__(self, model):
        super().__init__()
        self.model = model
        self.streams = {}

    def detect(self, index, image, timestamp):
        if index not in self.streams:
            vision = mp.tasks.vision
            options = vision.HandLandmarkerOptions(
                base_options=mp.tasks.BaseOptions(model_asset_buffer=self.model),
                running_mode=vision.RunningMode.VIDEO, num_hands=1,
                min_hand_detection_confidence=0.5, min_hand_presence_confidence=0.55)
            self.streams[index] = self.enter_context(vision.HandLandmarker.create_from_options(options))
        return self.streams[index].detect_for_video(image, timestamp)


@dataclass
class HandPose:
    index: int
    body_wrist: tuple
    reach: float
    joints: list
    origin: tuple
    size: int
    gray: np.ndarray


def refine_hands(detector, rgb, rect, body, motion, hints, recent, timestamp):
    h, w = rgb.shape[:2]
    hands = []
    for i, opposite_wrist in ((15, 16), (16, 15)):
        wx, wy, score = body[i]
        ex, ey, elbow_score = body[i-2]
        hint = hints.get(i)
        previous = recent.get(i)
        weak_wrist = score < 0.28 or (score < 0.55 and elbow_score < 0.5)
        if weak_wrist and hint is None and previous is None:
            continue
        if weak_wrist:
            wx, wy = hint[0] if hint is not None else previous.joints[0]
        wrist = hint[0] if hint is not None else (wx, wy)
        tips = [body[j][:2] for j in (i+2, i+4, i+6) if body[j][2] >= 0.5]
        forearm = dist(wrist, (ex, ey)) if elbow_score >= 0.5 else 0
        reach = max([12, 0.65*forearm] + [dist(wrist, tip) for tip in tips])
        if weak_wrist and previous is not None:
            reach = previous.reach
        if tips:
            cx = (wx + sum(x for x, _ in tips)/len(tips))/2
            cy = (wy + sum(y for _, y in tips)/len(tips))/2
        else:
            cx, cy = wrist
        dx, dy = motion.get(i, (0, 0))
        travel = min(dist((0, 0), (dx, dy)), reach)
        if hint:
            palm = [hint[j] for j in (0, 5, 9, 13, 17) if hint[j]]
            cx, cy = (sum(p[k] for p in palm)/len(palm) for k in (0, 1))
            reach = max(reach, max(dist(wrist,p) for p in hint if p))
        else:
            cx += max(-reach/2, min(reach/2, dx*0.45))
            cy += max(-reach/2, min(reach/2, dy*0.45))
            if weak_wrist:
                cx, cy = wrist
                travel = reach
        size = min(w, h, max(48, round(3.4*reach + 1.5*travel)))
        x = min(w-size, max(0, round(cx-rect[0]-size/2)))
        y = min(h-size, max(0, round(cy-rect[1]-size/2)))
        patch = rgb[y:y+size, x:x+size].copy()
        image = mp.Image(image_format=mp.ImageFormat.SRGB, data=patch)
        result = detector.detect(i, image, timestamp)
        if not result.hand_landmarks:
            continue
        joints = [(rect[0]+x+p.x*size, rect[1]+y+p.y*size)
                  if 0 <= p.x < 1 and 0 <= p.y < 1 else None for p in result.hand_landmarks[0]]
        if joints[0] is None:
            continue
        distance = dist(joints[0], wrist)
        other = body[opposite_wrist]
        if distance > 0.75*reach + travel or (other[2] >= 0.55 and dist(joints[0], other[:2])+4 < distance):
            continue
        n = min(160, size)
        gray = cv2.cvtColor(cv2.resize(patch, (n, n), interpolation=cv2.INTER_LINEAR), cv2.COLOR_RGB2GRAY)
        hands.append(HandPose(i, (wx, wy), reach, joints, (rect[0]+x, rect[1]+y), size, gray))
    if len(hands) == 2 and dist(hands[0].joints[0], hands[1].joints[0]) < 0.25*min(h.reach for h in hands):
        return [min(hands, key=lambda h: dist(h.joints[0], h.body_wrist))]
    return hands


def follow_pixels(hand, rgb, rect, body):
    """Match measured finger landmarks into this frame, checking the reverse match."""
    wx, wy, score = body[hand.index]
    dx, dy = (wx-hand.body_wrist[0], wy-hand.body_wrist[1]) if score >= 0.28 else (0, 0)
    if dist((0, 0), (dx, dy)) > 2.8*hand.reach:
        return None
    ox, oy = hand.origin[0]+dx, hand.origin[1]+dy
    n = hand.gray.shape[0]
    step = hand.size/n
    # Pixel centres use the same convention as resize() in the measurement frame.
    matrix = np.float32([[step, 0, ox-rect[0]+(step-1)/2], [0, step, oy-rect[1]+(step-1)/2]])
    patch = cv2.warpAffine(rgb, matrix, (n, n), flags=cv2.INTER_LINEAR | cv2.WARP_INVERSE_MAP)
    gray = cv2.cvtColor(patch, cv2.COLOR_RGB2GRAY)
    ids = [i for i, p in enumerate(hand.joints) if p is not None]
    pts = np.float32([hand.joints[i] for i in ids])
    start = ((pts-np.float32(hand.origin)+0.5)/step-0.5).reshape(-1,1,2)
    opts = dict(winSize=(15, 15), maxLevel=2,
                criteria=(cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_COUNT, 15, 0.03))
    end, good, err = cv2.calcOpticalFlowPyrLK(hand.gray, gray, start, None, **opts)
    back, reverse, _ = cv2.calcOpticalFlowPyrLK(gray, hand.gray, end, None, **opts)
    valid = good.ravel().astype(bool) & reverse.ravel().astype(bool) & (err.ravel() < 27)
    valid &= np.linalg.norm((start-back).reshape(-1,2), axis=1) < 2.1
    pos = (end.reshape(-1,2)+0.5)*step - 0.5 + np.float32([ox, oy])
    valid &= (pos[:,0]>=rect[0]) & (pos[:,0]<rect[2]) & (pos[:,1]>=rect[1]) & (pos[:,1]<rect[3])
    palm = valid & np.isin(ids, (0,5,9,13,17))
    if np.count_nonzero(palm) < 3:
        return None
    shift = np.median((pos-pts)[palm], axis=0)
    valid &= np.linalg.norm(pos-pts-shift, axis=1) < max(6, 0.55*hand.reach)
    if np.count_nonzero(valid & palm) < 3 or np.count_nonzero(valid) < 9:
        return None
    wrist = pos[0] if valid[0] else pts[0]+shift
    other = body[16 if hand.index == 15 else 15]
    own_distance = dist(wrist, (wx, wy))
    if score >= 0.28 and own_distance > 1.35*hand.reach:
        return None
    if other[2] >= 0.55 and dist(wrist, other[:2]) < min(0.5*hand.reach, own_distance-4):
        return None
    joints = [None]*21
    for i, point, ok in zip(ids, pos, valid):
        if ok:
            joints[i] = (float(point[0]), float(point[1]))
    joints[0] = tuple(map(float, wrist))
    return joints
