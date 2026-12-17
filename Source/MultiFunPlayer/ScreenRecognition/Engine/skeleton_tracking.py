"""Single-person landmark tracking without hand, contour or segmentation inference."""
import math
from statistics import median
import time

import cv2

from tracking import desktop_points, focus_region, make_tracker, pose_image, torso_anchors, vision


# The player sends the overlay selection in the upper bits of its layer mask.
KEYS = ("screen", "sk_pelvis", "sk_shoulders", "sk_knees", "sk_nose",
        "sk_left_wrist", "sk_right_wrist", "sk_left_elbow", "sk_right_elbow",
        "sk_left_knee", "sk_right_knee", "sk_left_ankle", "sk_right_ankle")
JOINTS = dict(zip(KEYS[4:], (0, 15, 16, 13, 14, 25, 26, 27, 28)))


def centers(body):
    if not body or len(body) != 33 or not all(math.isfinite(x) for p in body for x in p):
        return {}, []
    targets = {key: body[i][:2] for key, i in JOINTS.items() if body[i][2] >= .65}
    for key, i in (("sk_shoulders", 11), ("sk_pelvis", 23), ("sk_knees", 25)):
        if min(body[i][2], body[i+1][2]) >= .65:
            targets[key] = tuple((body[i][k]+body[i+1][k])*.5 for k in (0, 1))
    proxies = []
    sides = torso_anchors(body)
    if sides:
        for key, xy, single in (("sk_pelvis", sides[0], sides[2]), ("sk_shoulders", sides[1], sides[3])):
            if single:
                targets[key] = xy
                proxies.append(key)
    return targets, proxies


def body_size(body, targets):
    shoulder = targets.get("sk_shoulders")
    hip = targets.get("sk_pelvis")
    lengths = []
    if shoulder and hip:
        lengths.append(math.dist(shoulder, hip))
    if min(body[11][2], body[12][2]) >= .65:
        lengths.append(1.25*math.dist(body[11][:2], body[12][:2]))
    if shoulder and "sk_nose" in targets:
        lengths.append(1.8*math.dist(shoulder, targets["sk_nose"]))
    if hip and "sk_knees" in targets:
        lengths.append(math.dist(hip, targets["sk_knees"]))
    return max(lengths, default=0.)


class SkeletonLock:
    """Only measured points drive motion. Missing samples never repeat coordinates."""
    def __init__(self):
        self.last = None
        self.time = -1.
        self.size = 0.
        self.thumb = None
        self.last_strong = {}

    def update(self, body, now, thumb=None):
        targets, proxies = centers(body)
        size = body_size(body, targets) if targets else 0.
        core = ("sk_shoulders", "sk_pelvis")
        if self.last is not None and now-self.time > .20:
            return None
        if size < 24 or not any(k in targets for k in core):
            if self.last is None:
                return None
            return {"skeleton": (), "match": "hold", "targets": {}, "proxies": []}
        if self.last is not None:
            common = [key for key in core if key in self.last and key in targets]
            if not common or not .48 < size/self.size < 2.1:
                return None
            if min(math.dist(self.last[k], targets[k]) for k in common) > max(32., .70*self.size):
                return None
            if self.thumb is not None and thumb is not None and cv2.absdiff(thumb, self.thumb).mean() > 55:
                return None
            # A short dip in a limb's confidence is common during turns.
            # Require a current joint, its adjacent bone and a small displacement.
            # Weak observations alone cannot acquire or sustain the joint.
            for key, i in JOINTS.items():
                if (i == 0 or key in targets or key not in self.last or
                        now-self.last_strong.get(key, -1.) > .15):
                    continue
                p, parent = body[i], body[i-2]
                if (p[2] >= .52 and parent[2] >= .6 and
                        .09*size < math.dist(p[:2], parent[:2]) < 1.5*size and
                        math.dist(p[:2], self.last[key]) <= .32*size):
                    targets[key] = p[:2]
            if "sk_knees" not in targets and "sk_left_knee" in targets and "sk_right_knee" in targets:
                targets["sk_knees"] = tuple((a+b)/2 for a, b in zip(targets["sk_left_knee"], targets["sk_right_knee"]))
        for key, i in JOINTS.items():
            if body[i][2] >= .65:
                self.last_strong[key] = now
        self.last, self.time, self.size, self.thumb = targets, now, size, thumb
        return {"skeleton": body, "match": "skeleton", "targets": targets,
                "proxies": proxies, "size": round(size, 1)}


def pelvis_observation(body, world, turn=0):
    """Projected scale (px/m), hip yaw, hip roll and trunk pitch (degrees).

    The world origin moves with the hips. Screen displacement comes from
    sk_pelvis, while only relative depth can be inferred from image scale.
    """
    if not body or len(body) != 33 or not world or len(world) != 33:
        return None
    p = {}
    for i in (11, 12, 23, 24):
        if not body[i][2] >= .65:
            return None
        x, y, z = world[i].x, world[i].y, world[i].z
        if not all(math.isfinite(n) for n in (x, y, z, *body[i][:2])):
            return None
        # Undo the same detection rotation as landmark_points.
        p[i] = ((x, y, z), (-y, x, z), (-x, -y, z), (y, -x, z))[turn]

    hx, hy, hz = (a-b for a, b in zip(p[23], p[24]))
    tx, ty, tz = ((a+b-c-d)*.5 for a, b, c, d in zip(p[11], p[12], p[23], p[24]))
    width, height = math.hypot(hx, hy, hz), math.hypot(tx, ty, tz)
    flat = math.hypot(hx, hz)
    if not (.07 < width < .65 and .14 < height < 1.1 and flat > .25*width):
        return None
    yaw, roll = math.atan2(hz, hx), math.atan2(hy, flat)
    # Resolve the trunk in the plane perpendicular to the hip line. Its
    # forward inclination approximates tilt, which two hip points cannot fix.
    forward = (tx*hz - tz*hx)/flat
    up = ((tx*hx + tz*hz)*hy/flat - ty*flat)/width
    if math.hypot(forward, up) < .6*height:
        return None
    pitch = math.atan2(forward, up)

    # Use several projected torso lengths. Ignore foreshortened segments
    # instead of interpreting a turn to profile as a large change of depth.
    scales = []
    for i, j in ((11, 23), (12, 24), (11, 24), (12, 23), (11, 12), (23, 24)):
        projected = math.dist(p[i][:2], p[j][:2])
        if projected >= max(.10, .5*math.dist(p[i], p[j])):
            scales.append(math.dist(body[i][:2], body[j][:2])/projected)
    if len(scales) < 3:
        return None
    scale = median(scales)
    if not 10 < scale < 100000 or sum(abs(s-scale) < .25*scale for s in scales) < 3:
        return None
    return [round(scale, 3), *(round(math.degrees(v), 3) for v in (yaw, roll, pitch))]


def follow_skeleton(data, source, screen, points, stop, publish, turn=0, border=False):
    rect = focus_region(points, screen)
    lock = SkeletonLock()
    stamp = -1
    with make_tracker(data, vision.RunningMode.VIDEO, masks=False) as net:
        while not stop.is_set():
            start = time.perf_counter()
            rgb, backend = source.read(rect, screen)
            stamp = max(stamp+1, int(start*1000))
            image, pad = pose_image(rgb, 640, turn, border)
            result = net.detect_for_video(image, stamp)
            body = desktop_points(result, rect, turn, pad)
            thumb = cv2.resize(rgb, (32, 20), interpolation=cv2.INTER_AREA)
            sample = lock.update(body, start, thumb)
            worlds = getattr(result, "pose_world_landmarks", None)
            if sample and sample["skeleton"] and isinstance(worlds, (list, tuple)) and worlds:
                sample["pelvis"] = pelvis_observation(body, worlds[0], turn)
            publish(sample, backend, start)
            if not sample:
                return
            if sample["skeleton"]:
                target = focus_region(body, screen)
                if max(abs(a-b) for a, b in zip(rect, target)) > .10*min(rect[2]-rect[0], rect[3]-rect[1]):
                    rect = target
                    lock.thumb = None
            stop.wait(max(0, 1/60 - (time.perf_counter()-start)))
