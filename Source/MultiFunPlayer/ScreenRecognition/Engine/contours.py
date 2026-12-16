"""Localize visible body regions, then fit their boundaries to the current image."""
from dataclasses import dataclass
from math import dist
from pathlib import Path

import cv2
import numpy as np

# Class indices are from the embedded NudeNet 320n label map. In particular
# class 0 means covered clothing and must not trigger a genital detection.
REGION_CLASSES = {
    "chest": (3, 5, 16),
    "hips": (2, 17),
    "abdomen": (8, 13),
    "armpit": (10, 11),
    "genitals": (4, 14),
}


def region_anchor(kind, body):
    shoulders = midpoint(body, 11)
    hips = midpoint(body, 23)
    if kind == "abdomen":
        if shoulders and hips:
            return tuple(0.33*s + 0.67*h for s, h in zip(shoulders, hips))
        return None
    if kind in ("hips", "genitals"):
        return hips
    return shoulders


@dataclass
class Region:
    kind: str
    anchor: tuple
    center: tuple
    size: tuple
    neighbor: tuple | None = None


@dataclass
class Outline:
    kind: str
    center: tuple
    vertices: list
    supported: list


def midpoint(body, index):
    a, b = body[index:index+2]
    if min(a[2], b[2]) < 0.40:
        return None
    return ((a[0]+b[0])/2, (a[1]+b[1])/2)


def torso_crop(body, rect):
    shoulders, hips = midpoint(body, 11), midpoint(body, 23)
    if shoulders and hips:
        length = max(dist(shoulders, hips), dist(body[11][:2], body[12][:2]))
        cx, cy = [(a+b)/2 for a, b in zip(shoulders, hips)]
        cy += 0.13*(hips[1]-shoulders[1])
    elif shoulders:
        length = 1.5*dist(body[11][:2], body[12][:2])
        cx, cy = shoulders[0], shoulders[1]+0.35*length
    elif hips:
        length = 2.0*dist(body[23][:2], body[24][:2])
        cx, cy = hips
    else:
        return None
    if length < 32:
        return None
    x, y, right, bottom = rect
    return (max(x, round(cx-length)), max(y, round(cy-1.22*length)),
            min(right, round(cx+length)), min(bottom, round(cy+1.22*length)))


class RegionDetector:
    def __init__(self):
        path = Path(__file__).resolve().parent / "models" / "regions-320n.onnx"
        self.model = cv2.dnn.readNetFromONNX(np.frombuffer(path.read_bytes(), dtype=np.uint8))

    def detect(self, rgb, rect, body):
        crop = torso_crop(body, rect)
        if crop is None:
            return []
        x, y, right, bottom = crop
        roi = rgb[y-rect[1]:bottom-rect[1], x-rect[0]:right-rect[0]]
        if min(roi.shape[:2]) < 32:
            return []
        return self.decode(self.predict(roi), crop, body)

    def predict(self, roi):
        h, w = roi.shape[:2]
        # Keep the crop at the top-left while padding to a square.
        side = max(w, h)
        scale = 320/side
        padded = np.zeros((320, 320, 3), np.uint8)
        rw, rh = round(scale*w), round(scale*h)
        padded[:rh, :rw] = cv2.resize(roi, (rw, rh))
        self.model.setInput(cv2.dnn.blobFromImage(padded, 1/255))
        return self.model.forward()[0].T

    @staticmethod
    def decode(predictions, crop, body):
        x, y, right, bottom = crop
        side = max(right-x, bottom-y)
        regions = []
        for kind, classes in REGION_CLASSES.items():
            anchor = region_anchor(kind, body)
            if not anchor:
                continue
            scores = predictions[:, 4:][:, classes].max(axis=1)
            threshold = 0.60 if kind == "genitals" else 0.40
            keep = scores >= threshold
            if not keep.any():
                continue
            if kind == "genitals":
                keep &= np.isin(predictions[:, 4:].argmax(axis=1), classes)
                if not keep.any():
                    continue
            scores = scores[keep]
            boxes = predictions[keep, :4]*(side/320)
            boxes[:, :2] -= boxes[:, 2:]/2
            accepted = []
            for j in cv2.dnn.NMSBoxes(boxes, scores, 0.39, 0.38):
                bx, by, bw, bh = map(float, boxes[j])
                center = (x+bx+bw/2, y+by+bh/2)
                max_distance = 0.18 if kind == "genitals" else 0.28
                if min(bw, bh) < 12 or dist(center, anchor) > side*max_distance:
                    continue
                if not (x <= center[0] < right and y <= center[1] < bottom):
                    continue
                if any(dist(center, other.center) < 0.55*max(bw, other.size[0]) for other in accepted):
                    continue
                accepted.append(Region(kind, anchor, center, (bw, bh)))
                if len(accepted) == 2 or kind in ("genitals", "abdomen"):
                    break
            if len(accepted) == 2:
                a, b = accepted
                a.neighbor = (b.center, b.size[0])
                b.neighbor = (a.center, a.size[0])
            regions.extend(accepted)
        return regions


# Sample colour and foreground probability along rays extending beyond each box.
ANGLES = np.arange(64, dtype=np.float32)*(2*np.pi/64)
RADII = np.linspace(0, 1.45, 59, dtype=np.float32)
RAY_X = np.cos(ANGLES)[:, None]*RADII
RAY_Y = np.sin(ANGLES)[:, None]*RADII


def exclude_occlusions(mask, xs, ys, region, body, rect, cx, cy):
    # Forearms and hands can be part of the same person mask as the torso.
    for first, last in ((13, 15), (14, 16), (15, 19), (16, 20)):
        ax, ay, va = body[first]
        bx, by, vb = body[last]
        if min(va, vb) < 0.55:
            continue
        vx, vy = bx-ax, by-ay
        rx = xs-(ax-rect[0])
        ry = ys-(ay-rect[1])
        t = np.clip((rx*vx+ry*vy)/max(vx*vx+vy*vy, 1), 0, 1)
        radius = region.size[0]*(0.17 if region.kind == "chest" else 0.09)
        mask[(rx-t*vx)**2+(ry-t*vy)**2 < radius**2] = 0
    if region.neighbor:
        center, width = region.neighbor
        dx, dy = center[0]-region.center[0], center[1]-region.center[1]
        split = region.size[0]/(region.size[0]+width)
        mask[(xs-cx)*dx+(ys-cy)*dy > (dx*dx+dy*dy)*split] = 0


def fit_outline(region, body, rgb, rect, person_mask):
    anchor = region_anchor(region.kind, body)
    w, h = region.size
    if not anchor or dist(anchor, region.anchor) > 1.6*max(w, h):
        return None
    cx = region.center[0]+anchor[0]-region.anchor[0]-rect[0]
    cy = region.center[1]+anchor[1]-region.anchor[1]-rect[1]
    xs, ys = cx+0.5*w*RAY_X, cy+0.5*h*RAY_Y
    height, width = rgb.shape[:2]
    mask = cv2.remap(person_mask, xs*(person_mask.shape[1]/width),
                     ys*(person_mask.shape[0]/height), cv2.INTER_LINEAR)
    visible_mask = mask.copy()
    exclude_occlusions(mask, xs, ys, region, body, rect, cx, cy)
    if mask[:, :16].mean() < 0.65:
        return None
    colors = cv2.remap(rgb, xs, ys, cv2.INTER_LINEAR).astype(np.float32)
    colors = cv2.GaussianBlur(colors, (5, 3), 1.1)
    # Compare both sides of each candidate boundary. Prefer a drop in foreground
    # probability and strong colour changes close to the detected extent.
    edge = np.linalg.norm(colors[:, 4:] - colors[:, :-4], axis=2)
    drop = np.maximum(visible_mask[:, :-4] - visible_mask[:, 4:], 0)
    radii = RADII[2:-2]
    evidence = np.minimum(edge/52, 1.45) + 0.55*drop
    score = evidence - 8*(radii-0.99)**2
    score[mask[:, :-4] < 0.4] = -10
    score[:, radii < 0.5] = -10
    # Keep adjacent rays on the same edge, including across the angle wrap.
    best = score.argmax(axis=1)
    for _ in range(3):
        neighbor = (np.roll(radii[best], 1)+np.roll(radii[best], -1))/2
        best = (score-18*(radii-neighbor[:, None])**2).argmax(axis=1)
    rows = np.arange(len(ANGLES))
    radius = radii[best]
    radius = 0.5*radius + 0.25*(np.roll(radius, 1)+np.roll(radius, -1))
    # Stop at the silhouette even when the detector extends into the background.
    limit = np.argmax(np.column_stack((mask < 0.40, np.ones(len(mask), bool))), axis=1)
    radius = np.minimum(radius, RADII[np.minimum(limit, len(RADII)-1)])
    if (radius < 0.48).sum() > 10:
        return None
    edge_index = np.clip(np.rint(radius/RADII[1]).astype(int)-2, 0, len(radii)-1)
    supported = evidence[rows, edge_index] >= 0.4
    if supported.sum() < 9:
        return None
    vertices = np.column_stack((cx+0.5*w*radius*np.cos(ANGLES), cy+0.5*h*radius*np.sin(ANGLES)))
    vertices += np.float32(rect[:2])
    moments = cv2.moments(vertices)
    if moments["m00"] < w*h*0.32:
        return None
    center = (moments["m10"]/moments["m00"], moments["m01"]/moments["m00"])
    return Outline(region.kind, center, vertices.tolist(), supported.tolist())


class ContourTracker:
    """Keep one outstanding detector request. Always fit against the latest pixels."""
    def __init__(self, detector):
        self.detector = detector
        self.pending = None
        self.submitted = self.measured = -1.0
        self.regions = []

    def update(self, worker, rgb, rect, body, mask, start):
        if self.pending is not None and self.pending.done():
            self.regions = self.pending.result()
            self.measured = self.submitted
            self.pending = None
        if self.pending is None and start-self.submitted >= 0.06:
            self.pending = worker.submit(self.detector.detect, rgb, rect, body)
            self.submitted = start
        if start-self.measured > 0.22 or mask is None:
            return []
        outlines = []
        for region in self.regions:
            outline = fit_outline(region, body, rgb, rect, mask)
            if outline:
                outlines.append(outline)
        return sorted(outlines, key=lambda o: o.center[0])
