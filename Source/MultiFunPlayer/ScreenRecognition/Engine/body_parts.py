"""Segment the tracked person's visible surface with the BodyPix part heatmaps."""
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from contours import Outline


# BodyPix predicts the two sides of the face and the front/back of each limb.
# Combine those views into one contour per anatomical part.
PARTS = (
    "head", "left_upper_arm", "right_upper_arm", "left_forearm", "right_forearm",
    "left_hand", "right_hand", "torso", "left_thigh", "right_thigh", "left_calf",
    "right_calf", "left_foot", "right_foot",
)
LABELS = np.uint8([1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 14])
INPUT_W, INPUT_H = 193, 321
MAP_Y, MAP_X = np.indices((161, 97), dtype=np.float32)


@dataclass
class PartMap:
    labels: np.ndarray
    origin: tuple
    scale: float
    landmarks: np.ndarray


class PartSegmenter:
    def __init__(self):
        path = Path(__file__).resolve().parent / "models" / "bodypix.onnx"
        self.model = cv2.dnn.readNetFromONNX(np.frombuffer(path.read_bytes(), np.uint8))

    def segment(self, rgb, rect, body):
        landmarks = np.asarray(body, np.float32)
        visible = landmarks[landmarks[:, 2] >= 0.5, :2]
        if len(visible) < 3:
            return None
        low, high = visible.min(axis=0), visible.max(axis=0)
        center = (low+high)/2
        # Align the centre of the visible pose with the centre of a padded crop.
        # Keep extra room for the top of the head, hands and clothing.
        w, h = high-low
        scale = max((w+0.14*h)/(INPUT_W-1), (h+0.20*max(w, h))/(INPUT_H-1), 0.2)
        origin = center - np.float32([(INPUT_W-1)/2, (INPUT_H-1)/2])*scale
        matrix = np.float32([[scale, 0, origin[0]-rect[0]], [0, scale, origin[1]-rect[1]]])
        image = cv2.warpAffine(rgb, matrix, (INPUT_W, INPUT_H),
                               flags=cv2.WARP_INVERSE_MAP | cv2.INTER_LINEAR)
        self.model.setInput(cv2.dnn.blobFromImage(image, 1/127.5, mean=(127.5,)*3))
        parts, foreground = self.model.forward(["float_part_heatmaps", "float_segments"])
        # Stride 16, with align_corners sampling at half the input resolution.
        scores = cv2.remap(parts[0].transpose(1, 2, 0).copy(), MAP_X/8, MAP_Y/8, cv2.INTER_LINEAR)
        labels = LABELS[scores.argmax(axis=2)]
        confidence = cv2.remap(foreground[0, 0], MAP_X/8, MAP_Y/8, cv2.INTER_LINEAR)
        labels[confidence < -1.5] = 0
        return PartMap(labels, origin, 2*scale, landmarks)


def align_labels(parts, body, rect, width, height):
    """Warp the last part map to the live frame using nearby joint displacements."""
    current = np.asarray(body, np.float32)
    previous = parts.landmarks
    common = np.minimum(current[:, 2], previous[:, 2]) >= 0.5
    # Avoid over-weighting the dense face and hand landmarks.
    common[1:11] = False
    common[17:23] = False
    if common.sum() < 3:
        return None
    now = current[common, :2]
    delta = previous[common, :2]-now
    if np.max(np.abs(delta)) > 90*parts.scale:
        return None
    x, y, right, bottom = rect
    # Interpolate on a small grid, then expand to the foreground mask.
    gx = np.linspace(x, right, 25, dtype=np.float32)
    gy = np.linspace(y, bottom, 25, dtype=np.float32)
    dx = gx[None, :, None]-now[:, 0]
    dy = gy[:, None, None]-now[:, 1]
    weights = 1 / (dx*dx + dy*dy + (parts.scale*6)**2)**2
    shift = (weights @ delta) / weights.sum(axis=2, keepdims=True)
    coords = cv2.resize(shift, (width, height), interpolation=cv2.INTER_LINEAR)
    coords[:, :, 0] += np.arange(width, dtype=np.float32)*((right-x)/width) + x-parts.origin[0]
    coords[:, :, 1] += np.arange(height, dtype=np.float32)[:, None]*((bottom-y)/height) + y-parts.origin[1]
    return cv2.remap(parts.labels, coords/parts.scale, None, cv2.INTER_NEAREST)


def extract_parts(parts, body, rect, mask):
    height, width = mask.shape[:2]
    factor = min(1, 280/max(width, height))
    w, h = max(1, round(width*factor)), max(1, round(height*factor))
    labels = align_labels(parts, body, rect, w, h)
    if labels is None:
        return []
    labels = cv2.medianBlur(labels, 3)
    labels[cv2.resize(mask, (w, h)) < 0.45] = 0
    x, y, right, bottom = rect
    scale = np.float32([(right-x)/w, (bottom-y)/h])
    outlines = []
    for index, kind in enumerate(PARTS, 1):
        binary = cv2.inRange(labels, index, index)
        contours, _ = cv2.findContours(binary, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        if not contours:
            continue
        largest = max(contours, key=cv2.contourArea)
        moments = cv2.moments(largest)
        if moments["m00"] < 12:
            continue
        polygon = cv2.approxPolyDP(largest, 0.85, True).reshape(-1, 2)
        if len(polygon) < 3:
            continue
        centroid = np.float32([moments["m10"], moments["m01"]])/moments["m00"]
        center = tuple((centroid+0.5)*scale + (x, y))
        vertices = ((polygon+0.5)*scale + (x, y)).tolist()
        outlines.append(Outline(kind, center, vertices, []))
    return outlines


class PartTracker:
    def __init__(self, segmenter):
        self.segmenter = segmenter
        self.pending = None
        self.submitted = self.measured = -1.0
        self.parts = None

    def update(self, worker, rgb, rect, body, mask, start):
        if self.pending is not None and self.pending.done():
            self.parts = self.pending.result()
            self.measured = self.submitted
            self.pending = None
        if self.pending is None and start-self.submitted >= 0.055:
            self.pending = worker.submit(self.segmenter.segment, rgb, rect, body)
            self.submitted = start
        if self.parts is None or mask is None or start-self.measured > 0.2:
            return []
        return extract_parts(self.parts, body, rect, mask)
