"""Two independent image measurements for close-ups, without a whole-body pose."""
from dataclasses import dataclass
from concurrent.futures import ThreadPoolExecutor
from itertools import cycle
from math import dist, isfinite
from pathlib import Path
import time

import cv2
import mediapipe as mp
import numpy as np
from mediapipe.tasks.python.vision.face_landmarker import FaceLandmarker, FaceLandmarkerOptions

from capture import DesktopCapture
from contours import RegionDetector
from tracking import search_regions

MODELS = Path(__file__).resolve().parent / "models"
LIP_RING = (61, 185, 40, 39, 37, 0, 267, 269, 270, 409, 291,
            375, 321, 405, 314, 17, 84, 181, 91, 146)


@dataclass(frozen=True)
class Mark:
    center: tuple
    size: float
    outline: tuple
    source: str = "direct"
    facing: int = 0


FLOW_SECONDS = .45
REACQUIRE_SECONDS = .65
ANCHOR_SECONDS = 1.50
# Permit two slow detector passes and one quick pass with a visible mouth
# but no usable texture. Holds carry no motion coordinates.
ANCHOR_GRACE = .32


def _patch(rgb, rect, center, step):
    # Use the same physical pixel scale even when the detector reframes its crop.
    ox, oy = center[0]-80*step, center[1]-80*step
    transform = np.float32([[step, 0, ox-rect[0]], [0, step, oy-rect[1]]])
    tile = cv2.warpAffine(rgb, transform, (160, 160),
                          flags=cv2.WARP_INVERSE_MAP | cv2.INTER_LINEAR)
    return cv2.cvtColor(tile, cv2.COLOR_RGB2GRAY), np.float32([ox, oy])


def _outside_other(points, other):
    # Do not let the covering object drag the hidden point with it.
    outline = np.asarray(other.outline)
    pad = max(2, .035*other.size)
    if other.source == "local":
        polygon = outline.astype(np.float32)
        return np.array([cv2.pointPolygonTest(polygon, (float(x), float(y)), True) < -pad
                         for x, y in points])
    return np.any((points < outline.min(axis=0)-pad) | (points > outline.max(axis=0)+pad), axis=1)


class PatchTrack:
    """Track only image features sampled on the last directly recognized frame."""
    def __init__(self, rgb, rect, mark, other, is_mouth):
        self.mark = mark
        self.step = max(44, mark.size)/84
        self.gray, self.origin = _patch(rgb, rect, mark.center, self.step)
        mask = np.zeros_like(self.gray)
        if is_mouth:
            # Include the lower cheeks and nose when the lips disappear.
            cv2.ellipse(mask, (80, 69), (24, 23), 0, 0, 360, 255, -1)
        else:
            polygon = np.int32((np.float32(mark.outline)-self.origin)/self.step)
            cv2.fillConvexPoly(mask, polygon, 255)
            mask = cv2.erode(mask, np.ones((5, 5), np.uint8))
        pts = cv2.goodFeaturesToTrack(self.gray, 44, .015, 4, mask=mask, blockSize=5)
        self.pts = None
        if pts is None:
            return
        world = pts.reshape(-1, 2)*self.step + self.origin
        valid = _outside_other(world, other)
        valid &= np.all((world > np.array(rect[:2])+5) & (world < np.array(rect[2:])-5), axis=1)
        if valid.sum() >= 6:
            self.pts = pts[valid]

    def follow(self, rgb, rect, last, other):
        if self.pts is None:
            return None
        gray, origin = _patch(rgb, rect, last.center, self.step)
        opts = dict(winSize=(13, 13), maxLevel=2,
                    criteria=(cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_COUNT, 18, .03))
        dst, ok, error = cv2.calcOpticalFlowPyrLK(self.gray, gray, self.pts, None, **opts)
        back, rok, _ = cv2.calcOpticalFlowPyrLK(gray, self.gray, dst, None, **opts)
        good = (ok.ravel() != 0) & (rok.ravel() != 0) & (error.ravel() < 22)
        good &= np.linalg.norm((back-self.pts).reshape(-1, 2), axis=1) < 1.35
        world = dst.reshape(-1, 2)*self.step + origin
        good &= _outside_other(world, other)
        good &= np.all((world > np.array(rect[:2])+5) & (world < np.array(rect[2:])-5), axis=1)
        required = max(6, int(np.ceil(len(good)*.34)))
        if good.sum() < required:
            return None
        delta = (dst-self.pts).reshape(-1, 2)
        good &= np.linalg.norm(delta-np.median(delta[good], axis=0), axis=1) < 3.
        if good.sum() < required or min(np.ptp(self.pts[good, 0], axis=0)) < 6:
            return None
        dx, dy = np.median(delta[good], axis=0)*self.step + origin-self.origin
        def translated(p):
            return float(p[0]+dx), float(p[1]+dy)
        center = translated(self.mark.center)
        if (dist(center, last.center) > max(18, .38*self.mark.size)
                or not (rect[0] <= center[0] < rect[2] and rect[1] <= center[1] < rect[3])):
            return None
        return Mark(center, self.mark.size, tuple(map(translated, self.mark.outline)),
                    self.mark.source, self.mark.facing)


class SurroundTrack:
    """Validate motion in a band behind the reference, away from the approaching face.

    Always match back to a directly observed frame. Never promote an estimate to a
    new template or transfer a mouth displacement to the missing reference.
    """
    def __init__(self, rgb, rect, mouth, ref, now):
        self.pts = None
        self.when = now
        self.scale = max(52., ref.size, mouth.size)
        self.step = self.scale/102.
        self.axis = np.subtract(ref.center, mouth.center).astype(np.float32)
        gap = np.linalg.norm(self.axis)
        if gap < .25*self.scale or gap > 1.35*self.scale:
            return
        self.axis /= gap
        self.origin = np.asarray(ref.center, np.float32)
        self.last = self.origin.copy()
        self.offset = np.zeros(2, np.float32)
        self.gray, corner = self.patch(rgb, rect, self.last)
        self.center = (self.origin-corner)/self.step
        yy, xx = np.indices(self.gray.shape, dtype=np.float32)
        xx, yy = (xx-self.center[0])/102., (yy-self.center[1])/102.
        along = xx*self.axis[0]+yy*self.axis[1]
        across = xx*self.axis[1]-yy*self.axis[0]
        mask = ((along > .22) & (along < .86) & (abs(across) < .54)
                & (xx*xx+yy*yy > .36**2))
        pts = cv2.goodFeaturesToTrack(self.gray, 84, .005, 4, mask=mask.astype(np.uint8), blockSize=5)
        if pts is None:
            return
        valid = self.allowed(pts, corner, rect, mouth)
        if self.spread(pts[valid]):
            self.pts = pts[valid]

    def patch(self, rgb, rect, center):
        return _patch(rgb, rect, center+self.axis*(.46*self.scale), self.step)

    def allowed(self, pts, corner, rect, mouth):
        xy = pts.reshape(-1, 2)
        world = xy*self.step+corner
        delta = world-mouth.center
        # Profile landmarks can be just two close corners. Exclude a wider
        # area so a moving cheek, jaw or lips cannot become the reference.
        return (np.all((xy >= 6) & (xy < 154), axis=1)
                & np.all((world >= np.array(rect[:2])+6*self.step) &
                         (world < np.array(rect[2:])-6*self.step), axis=1)
                & (np.linalg.norm(delta, axis=1) > .30*mouth.size)
                & (delta @ self.axis > .12*mouth.size))

    def spread(self, pts):
        if len(pts) < 7:
            return False
        relative = (pts.reshape(-1, 2)-self.center)/102.
        return (np.count_nonzero(np.linalg.norm(relative, axis=1) > .51) >= 3 and
                np.count_nonzero(relative @ self.axis > .4) >= 2 and
                cv2.contourArea(cv2.convexHull(relative)) >= .018)

    def locate(self, rgb, rect, mouth, now):
        if self.pts is None or now-self.when > ANCHOR_SECONDS+.65:
            return None
        gray, corner = self.patch(rgb, rect, self.last)
        # The crop already follows last.center. A deeper pyramid mixes the
        # newly covered center into otherwise visible peripheral features.
        opts = dict(winSize=(15, 15), maxLevel=1,
                    criteria=(cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_COUNT, 18, .03))
        dst, ok, err = cv2.calcOpticalFlowPyrLK(self.gray, gray, self.pts, None, **opts)
        back, rok, _ = cv2.calcOpticalFlowPyrLK(gray, self.gray, dst, None, **opts)
        good = (ok.ravel() != 0) & (rok.ravel() != 0) & (err.ravel() < 16.)
        good &= np.linalg.norm((back-self.pts).reshape(-1, 2), axis=1) < 1.15
        good &= self.allowed(dst, corner, rect, mouth)
        required = max(7, int(np.ceil(.30*len(self.pts))))
        if good.sum() < required:
            return None
        old, new = self.pts[good], dst[good]
        matrix, inliers = cv2.estimateAffinePartial2D(old, new, method=cv2.RANSAC,
                                                     ransacReprojThreshold=2., maxIters=100)
        if matrix is None or not np.isfinite(matrix).all():
            return None
        keep = inliers.ravel() != 0
        if keep.sum() < max(required, .65*len(old)) or not self.spread(old[keep]):
            return None
        if not .88 < np.linalg.norm(matrix[:, 0]) < 1.14 or matrix[0, 0] < .86 or abs(matrix[1, 0]) > .24:
            return None
        # Check the actual neighborhoods as well as point coordinates. Reject
        # scene cuts and accidental matches on unrelated smooth skin/background.
        scores = []
        for a, b in zip(old[keep, 0], new[keep, 0]):
            patch_a = cv2.getRectSubPix(self.gray, (9, 9), tuple(a))
            patch_b = cv2.getRectSubPix(gray, (9, 9), tuple(b))
            scores.append(cv2.matchTemplate(patch_a, patch_b, cv2.TM_CCOEFF_NORMED)[0, 0])
        stable = np.asarray(scores) >= .75
        if stable.sum() < required or not self.spread(old[keep][stable]):
            return None
        center = (matrix[:, :2] @ self.center+matrix[:, 2])*self.step+corner
        if (dist(center, self.last) > max(14, .23*self.scale)
                or not (rect[0] <= center[0] < rect[2] and rect[1] <= center[1] < rect[3])):
            return None
        return center

    def confirm(self, rgb, rect, mouth, ref, now):
        center = self.locate(rgb, rect, mouth, now)
        if center is None or dist(center+self.offset, ref.center) > max(10., .14*self.scale):
            return False
        self.offset = ref.center-center
        self.last = center
        return True

    def follow(self, rgb, rect, mouth, last, now):
        center = self.locate(rgb, rect, mouth, now)
        if center is None:
            return None
        estimate = center+self.offset
        dx, dy = estimate-last.center
        if (dist(estimate, last.center) > max(14, .23*self.scale) or
                not (rect[0] <= estimate[0] < rect[2] and rect[1] <= estimate[1] < rect[3])):
            return None
        self.last = center
        return Mark(tuple(map(float, estimate)), last.size,
                    tuple((float(x+dx), float(y+dy)) for x, y in last.outline), "anchor")


class PairLock:
    def __init__(self):
        self.reset()

    def reset(self):
        self.pair = self.patches = None
        self.measured = -1.
        self.confirmations = 0
        self.candidate = self.anchor = None
        self.supported = -10.

    def update(self, rgb, rect, mouths, refs, now):
        gap = now-self.measured
        if self.pair and (gap > ANCHOR_SECONDS or
                          (gap > REACQUIRE_SECONDS and now-self.supported > ANCHOR_GRACE)):
            self.reset()
            return measurement(None, mouths, refs, "lost", False)
        pair, state = choose_pair(mouths, refs, self.pair)
        if pair:
            self.confirmations += 1
            # Only a template independently verified on another directly
            # measured frame may bridge a later loss.
            if self.confirmations >= 3:
                if self.candidate and self.candidate.confirm(rgb, rect, *pair, now):
                    self.anchor = self.candidate
                elif self.anchor and not self.anchor.confirm(rgb, rect, *pair, now):
                    self.anchor = None
            self.candidate = SurroundTrack(rgb, rect, *pair, now) if self.confirmations >= 2 else None
            self.supported = -10.
            self.measured = now
            self.pair = pair
            if self.confirmations >= 3:
                self.patches = (PatchTrack(rgb, rect, pair[0], pair[1], True),
                                PatchTrack(rgb, rect, pair[1], pair[0], False))
            return measurement(pair, mouths, refs, "paired", True)
        self.candidate = None
        if self.pair and self.patches and len(mouths)+len(refs) == 1:
            missing = 1 if mouths else 0
            visible = (mouths or refs)[0]
            old = self.pair[1-missing]
            if (.60 < visible.size/old.size < 1.67
                    and dist(visible.center, old.center) < max(30, .55*old.size)):
                recovered = None
                quality = "flow"
                if missing == 1 and self.anchor:
                    recovered = self.anchor.follow(rgb, rect, visible, self.pair[1], now)
                    if recovered is not None:
                        quality = "anchor"
                if recovered is None and gap <= FLOW_SECONDS:
                    recovered = self.patches[missing].follow(rgb, rect, self.pair[missing], visible)
                if recovered is not None:
                    a, b = (visible, recovered) if mouths else (recovered, visible)
                    checked, _ = choose_pair([a], [b], self.pair)
                    if checked:
                        self.pair = checked
                        if quality == "anchor":
                            self.supported = now
                        result = measurement(checked, mouths, refs, quality, True)
                        result["estimated"] = ("mouth", "penis")[missing]
                        return result
                # Keep the identity briefly but send no coordinates until evidence returns.
                self.pair = (visible, self.pair[1]) if mouths else (self.pair[0], visible)
                return measurement(None, mouths, refs, "hold", True)
        if self.pair and not mouths and not refs and now-max(self.measured, self.supported) <= .15:
            return measurement(None, mouths, refs, "waiting", True)
        self.reset()
        return measurement(None, mouths, refs, state, False)


def visible_references(rows, rect):
    """NudeNet 320n class 14 only. Never substitute a covered region or pose."""
    x, y, right, bottom = rect
    scores = rows[:, 4:]
    keep = (scores[:, 14] >= .60) & (scores.argmax(axis=1) == 14)
    if not keep.any():
        return []
    boxes = rows[keep, :4] * (max(right-x, bottom-y) / 320)
    boxes[:, :2] -= boxes[:, 2:]/2
    result = []
    for i in cv2.dnn.NMSBoxes(boxes, scores[keep, 14], .59, .38):
        bx, by, w, h = map(float, boxes[i])
        l, t = x+bx, y+by
        r, b = l+w, t+h
        if min(w, h) < 12 or not all(map(isfinite, (l, t, r, b))):
            continue
        # A box extending far outside a tile has an unreliable center.
        if l < x-.06*w or t < y-.06*h or r > right+.06*w or b > bottom+.06*h:
            continue
        result.append(Mark(((l+r)/2, (t+b)/2), max(w, h),
                           ((l, t), (r, t), (r, b), (l, b))))
    return result


def profile_mark(row, scale, rect):
    """YuNet gives two mouth corners even when a dense profile mesh is unavailable."""
    if len(row) != 15 or not np.isfinite(row).all() or row[14] < .80:
        return None
    x, y, right, bottom = rect
    fx, fy, fw, fh = (float(v)/scale for v in row[:4])
    if min(fw, fh) < 34 or not .38 < fw/fh < 1.24:
        return None
    eye1, eye2, nose, a, b = [(x+float(row[i])/scale, y+float(row[i+1])/scale)
                             for i in range(4, 14, 2)]
    mid = ((a[0]+b[0])*.5, (a[1]+b[1])*.5)
    eye_y = (eye1[1]+eye2[1])*.5
    yaw = (nose[0]-x-fx)/fw-.5
    if not (abs(yaw) >= .17 and dist(eye1, eye2) < .26*fh and
            .018*fh < dist(a, b) < .38*fh and
            eye_y < nose[1] < mid[1] and .14*fh < mid[1]-eye_y < .62*fh and
            .48*fh < mid[1]-y-fy < .98*fh and abs(mid[0]-x-fx-fw/2) < .60*fw):
        return None
    if not all(x <= u < right and y <= v < bottom for u, v in (a, b, nose, eye1, eye2)):
        return None
    return Mark(mid, fh, (a, b), "profile", -1 if yaw < 0 else 1)


def _local_view(regions, rgb, rect, mouth, angle, factor):
    # Run the existing classifier on one normalized input. Restore both
    # the center and the oriented box in the original desktop coordinates.
    x, y, r, b = rect
    cx = mouth.center[0]-x + .24*mouth.size*mouth.facing
    cy = mouth.center[1]-y + .27*mouth.size
    scale = 320/(mouth.size*factor)
    matrix = cv2.getRotationMatrix2D((cx, cy), angle, scale)
    matrix[:, 2] += (160-cx, 160-cy)
    if mouth.facing > 0:
        # Normalize left/right profiles in the classifier input only.
        matrix[0] *= -1
        matrix[0, 2] += 319
    tile = cv2.warpAffine(rgb, matrix, (320, 320), flags=cv2.INTER_LINEAR)
    candidates = visible_references(regions.predict(tile), (0, 0, 320, 320))
    inverse = cv2.invertAffineTransform(matrix)
    inverse[:, 2] += (x, y)

    def restore(p):
        u, v = inverse @ (p[0], p[1], 1.)
        return float(u), float(v)

    found = []
    for mark in candidates:
        center = restore(mark.center)
        size = mark.size/scale
        outline = tuple(map(restore, mark.outline))
        if not (x <= center[0] < r and y <= center[1] < b and .12*mouth.size <= size <= 2.1*mouth.size):
            continue
        if not .045*mouth.size < dist(center, mouth.center) < min(1.32*mouth.size, 1.12*size):
            continue
        if sum(x <= u < r and y <= v < b for u, v in outline) < 3:
            continue
        found.append(Mark(center, size, outline, "local"))
    return found


def _view_pairs(regions, rgb, rect, mouth, parallel, deadline=None):
    views = ((-60, 2.45), (30, 2.45), (-45, 2.65), (-90, 2.3), (60, 2.3), (45, 2.6))
    direction = -1 if mouth.facing > 0 else 1
    for i in range(0, len(views), 2):
        if i and deadline is not None and time.perf_counter() >= deadline:
            return
        a, b = views[i:i+2]
        if parallel:
            pool, second_net = parallel
            future = pool.submit(_local_view, second_net, rgb, rect, mouth, b[0]*direction, b[1])
        first = _local_view(regions, rgb, rect, mouth, a[0]*direction, a[1])
        second = future.result() if parallel else _local_view(regions, rgb, rect, mouth, b[0]*direction, b[1])
        yield first
        yield second


def local_references(regions, rgb, rect, mouth, parallel=None, deadline=None):
    """A single weak response, or two inconsistent detections, cannot supply an anchor."""
    previous = []
    for candidates in _view_pairs(regions, rgb, rect, mouth, parallel, deadline):
        if len(candidates) > 1:
            return []
        if not candidates:
            continue
        hit = candidates[0]
        for other in previous:
            if (dist(hit.center, other.center) <= .13*min(hit.size, other.size)
                    and .63 < hit.size/other.size < 1.59):
                center = tuple((a+b)*.5 for a, b in zip(hit.center, other.center))
                # Shift the first observed box to the consensus center.
                outline = tuple((u+center[0]-other.center[0], v+center[1]-other.center[1])
                                for u, v in other.outline)
                return [Mark(center, other.size, outline, "local")]
        previous.append(hit)
    return []


class LipDetector:
    def __init__(self):
        model = np.frombuffer((MODELS/"yunet.onnx").read_bytes(), np.uint8)
        self.search = cv2.FaceDetectorYN.create("onnx", model, np.empty(0, np.uint8),
                                                (320, 320), .65, .35, 64)
        self.mesh = FaceLandmarker.create_from_options(FaceLandmarkerOptions(
            base_options=mp.tasks.BaseOptions(model_asset_buffer=(MODELS/"face_landmarker.task").read_bytes()),
            num_faces=2, min_face_detection_confidence=.5, min_face_presence_confidence=.65))

    def refine(self, crop, left, top):
        h, w = crop.shape[:2]
        if min(w, h) < 40:
            return []
        if max(w, h) > 512:
            s = 512/max(w, h)
            crop = cv2.resize(crop, (round(w*s), round(h*s)))
        frame = mp.Image(image_format=mp.ImageFormat.SRGB, data=np.ascontiguousarray(crop))
        found = []
        for lm in self.mesh.detect(frame).face_landmarks:
            def xy(i):
                return left+lm[i].x*w, top+lm[i].y*h

            # Three paired samples of the inner upper and lower lips.
            mid = tuple(sum(a)/6 for a in zip(*(xy(i) for i in (82, 13, 312, 87, 14, 317))))
            ring = tuple(xy(i) for i in LIP_RING)
            size = dist(xy(10), xy(152))
            if size < 35 or not .055*size < dist(xy(61), xy(291)) < .64*size:
                continue
            if not all(left <= px < left+w and top <= py < top+h for px, py in (*ring, mid)):
                continue
            found.append(Mark(mid, size, ring))
        return found

    def detect(self, rgb, rect, refs, *, reuse_profile=False):
        x, y = rect[:2]
        h, w = rgb.shape[:2]
        s = min(1, 640/max(w, h))
        image = cv2.resize(rgb, (round(w*s), round(h*s))) if s < 1 else rgb
        self.search.setInputSize((image.shape[1], image.shape[0]))
        _, proposals = self.search.detect(cv2.cvtColor(image, cv2.COLOR_RGB2BGR))
        mouths = []
        if proposals is not None:
            for row in proposals[:5]:
                fx, fy, fw, fh = (float(v)/s for v in row[:4])
                if max(fw, fh) < 34:
                    continue
                margin = .37*max(fw, fh)
                l, t = max(0, int(fx-margin)), max(0, int(fy-margin))
                r, b = min(w, int(fx+fw+margin)), min(h, int(fy+fh+margin))
                profile = profile_mark(row, s, rect)
                # On intervening frames use fresh five-point measurements
                # when the previous frame already established a profile.
                refined = [] if profile and reuse_profile else self.refine(rgb[t:b, l:r], x+l, y+t)
                if profile:
                    # A mesh found elsewhere inside a broad crop (e.g. an eye)
                    # cannot replace the mouth associated with this face.
                    refined = [m for m in refined if .52 < m.size/profile.size < 1.7 and
                               dist(m.center, profile.center) < .16*profile.size]
                    if not refined:
                        refined = [profile]
                for mark in refined:
                    if not any(dist(mark.center, p.center) < .22*mark.size for p in mouths):
                        mouths.append(mark)
        # In close-ups a cropped face may be missed by the proposal detector.
        if not mouths and refs:
            return self.refine(rgb, x, y)
        return mouths


def choose_pair(mouths, refs, previous=None):
    """Require a unique spatial match, then associate both ends across frames."""
    choices = []
    for mouth in mouths:
        for ref in refs:
            span = max(mouth.size, ref.size)
            gap = dist(mouth.center, ref.center)
            if not .06 < ref.size/mouth.size < 3 or gap > 1.55*span:
                continue
            if previous:
                if any(not .52 < m.size/p.size < 1.9 for m, p in zip((mouth, ref), previous)):
                    continue
                movement = [dist(m.center, p.center)/max(p.size, .45*span, 60)
                            for m, p in zip((mouth, ref), previous)]
                if max(movement) > .60:
                    continue
                score = sum(movement) + .1*gap/span
            else:
                score = gap/span
            choices.append((score, mouth, ref))
    choices.sort(key=lambda item: item[0])
    if not choices:
        return None, "changed" if previous and mouths and refs else "waiting"
    if len(choices) > 1 and choices[1][0] - choices[0][0] < .20:
        return None, "ambiguous"
    return choices[0][1:], "paired"


def focus(pair, screen):
    left, top, right, bottom = screen
    a, b = pair
    extent = round(max(360, 2.7*a.size, 2.4*b.size,
                       dist(a.center, b.center)+2*max(a.size, b.size)))
    w, h = min(right-left, extent), min(bottom-top, extent)
    cx, cy = ((p+q)/2 for p, q in zip(a.center, b.center))
    x = max(left, min(round(cx-w/2), right-w))
    y = max(top, min(round(cy-h/2-.18*a.size), bottom-h))
    return x, y, x+w, y+h


def near_mark(mark, screen):
    """Scan the neighborhood of a partial detection at a second scale."""
    l, t, r, b = screen
    size = round(max(420, 3.8*mark.size))
    w, h = min(r-l, size), min(b-t, size)
    x = max(l, min(round(mark.center[0]-w/2), r-w))
    y = max(t, min(round(mark.center[1]-h/2), b-h))
    return x, y, x+w, y+h


def measurement(pair, mouths, refs, state, locked):
    # Partial marks are useful for the preview, never for device control.
    if pair:
        marks = dict(zip(("mouth", "penis"), pair))
    else:
        marks = {key: values[0] for key, values in (("mouth", mouths), ("penis", refs))
                 if len(values) == 1}
    return {"marks": marks, "match": state, "locked": locked}


def detect_pair(regions, lips, rgb, rect, parallel=None, deadline=None):
    # Separate net instances avoid concurrent setInput on the same OpenCV net.
    if parallel:
        pool, second_net = parallel
        future = pool.submit(second_net.predict, rgb)
        mouths = lips.detect(rgb, rect, ())
        refs = visible_references(future.result(), rect)
        if not mouths and refs:
            mouths = lips.refine(rgb, *rect[:2])
    else:
        refs = visible_references(regions.predict(rgb), rect)
        mouths = lips.detect(rgb, rect, refs)
    if not refs and len(mouths) == 1:
        refs = local_references(regions, rgb, rect, mouths[0], parallel, deadline)
    return mouths, refs


class PairSession:
    def __init__(self):
        self.lock = PairLock()
        self.quick = False

    def sample(self, regions, lips, rgb, rect, parallel, start):
        # Alternate quick measurements with full redetection only after loss
        # has actually been observed and the context has passed verification.
        # No coordinates are copied from the preceding frame.
        lock = self.lock
        quick = (self.quick and lock.anchor is not None and lock.pair is not None
                 and start-lock.measured < ANCHOR_SECONDS-.15)
        if quick:
            mouths = lips.detect(rgb, rect, (), reuse_profile=lock.pair[0].source == "profile")
            refs = []
        else:
            deadline = start+.05 if lock.anchor is not None else None
            mouths, refs = detect_pair(regions, lips, rgb, rect, parallel, deadline)
        result = lock.update(rgb, rect, mouths, refs, start)
        self.quick = not quick and result["match"] == "anchor"
        return result, mouths, refs


def track_pair(stop, publish):
    cv2.setNumThreads(2)
    regions = RegionDetector()
    lips = LipDetector()
    try:
        with DesktopCapture() as source, ThreadPoolExecutor(max_workers=1) as pool:
            parallel = pool, RegionDetector()
            scans = cycle(search_regions(source.screens))
            session = PairSession()
            lock = session.lock
            nearby = None
            next_scan = 0.
            while not stop.is_set():
                if lock.pair is None:
                    if nearby is not None and time.perf_counter() < next_scan:
                        screen, rect = nearby
                    else:
                        screen, rect = next(scans)
                        next_scan = time.perf_counter() + .32
                start = time.perf_counter()
                rgb, backend = source.read(rect, screen)
                acquiring = lock.pair is None
                result, mouths, refs = session.sample(regions, lips, rgb, rect, parallel, start)
                if lock.pair:
                    nearby = None
                    target = focus(lock.pair, screen)
                    if acquiring or any(abs(a-b) > .14*max(target[2]-target[0], target[3]-target[1])
                                               for a, b in zip(rect, target)):
                        rect = target
                else:
                    state = result["match"]
                    if state == "waiting" and len(refs)+len(mouths) == 1:
                        mark = (refs or mouths)[0]
                        nearby = screen, near_mark(mark, screen)
                    elif state != "waiting" or nearby == (screen, rect):
                        nearby = None
                publish(result, backend, start)
                stop.wait(max(0, (1/45 if lock.pair else 1/24) - (time.perf_counter()-start)))
    finally:
        lips.mesh.close()
