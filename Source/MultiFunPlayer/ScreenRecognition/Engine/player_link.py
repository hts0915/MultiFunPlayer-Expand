"""MultiFunPlayer's built-in recognition session, hosted on a dedicated thread."""
import ctypes
import gc
import json
import math
import time
import traceback
from threading import Event


def motion_targets(body, hands, outlines):
    """Numeric centers for motion, independent of visibility of the overlay."""
    from tracking import torso_anchors
    groups = {}
    for outline in outlines:
        groups.setdefault(outline.kind, []).append(outline.center)
    points = {}
    for name, group in groups.items():
        points[name] = [sum(axis) / len(group) for axis in zip(*group)]
    for name, i in (("pelvis", 23), ("shoulders", 11)):
        a, b = body[i:i+2]
        if min(a[2], b[2]) >= .65:
            points[name] = [(a[0]+b[0])/2, (a[1]+b[1])/2]
    anchors = torso_anchors(body)
    if anchors:
        if anchors[2]:
            points["pelvis"] = anchors[0]
        if anchors[3]:
            points["shoulders"] = anchors[1]
    for side, wrist in (("left", 15), ("right", 16)):
        for name, index in (("wrist", wrist), ("knee", wrist+10)):
            if body[index][2] >= .65:
                points[side+"_"+name] = body[index][:2]
        hand = hands.get(wrist)
        if hand and hand[8] and body[wrist][2] >= .5:
            points[side+"_index"] = hand[8][:2]
    return {key: [round(float(x), 1), round(float(y), 1)]
            for key, (x, y) in points.items() if math.isfinite(x) and math.isfinite(y)}


def run(address):
    exchange = ctypes.CFUNCTYPE(ctypes.c_int, ctypes.c_char_p)(address)
    try:
        _track(exchange)
    except BaseException:
        exchange(b"!" + traceback.format_exc().encode("utf-8"))
    finally:
        # Tcl objects must be reclaimed on the thread that owns the interpreter.
        gc.collect()


def _track(exchange):
    import tkinter as tk
    from app import TrackerApp, PART_COLORS, REGIONS, LIMBS, HAND_CHAINS, win

    if exchange(None) < 0:
        return
    win.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    host = PlayerLink(exchange, PART_COLORS, REGIONS, LIMBS, HAND_CHAINS)
    root = tk.Tk()
    root.withdraw()
    app = TrackerApp(root, host)
    root.mainloop()
    if app.failure:
        raise RuntimeError(app.failure)


class PlayerLink:
    def __init__(self, exchange, parts, regions, limbs, chains):
        self.exchange = exchange
        self.parts, self.regions = parts, regions
        self.limbs, self.chains = limbs, chains
        self.disconnected = Event()
        self.track_id = 1
        self.layers = exchange(None)
        self.applied = None

    def track(self, stop, publish):
        from tracking import track as track_body

        class ModeStop:
            def is_set(inner):
                return stop.is_set() or self.layers & 112 != mode

            def wait(inner, seconds):
                return stop.wait(seconds) or inner.is_set()

        while not stop.is_set():
            mode = self.layers & 112
            publish(None, "", time.perf_counter())
            if mode == 16:
                from pair_tracking import track_pair
                track_pair(ModeStop(), publish)
            elif mode == 32:
                from duo_tracking import track_duo
                track_duo(ModeStop(), publish)
            else:
                track_body(ModeStop(), publish, skeleton=mode == 64)

    def measure(self, sample):
        # Called once per captured frame, never by the slower UI preview timer.
        body, _, captured, hands, outlines = sample
        quality = "direct"
        if isinstance(body, dict) and "skeleton" in body:
            quality = body["match"]
            points = body["targets"]
        elif isinstance(body, dict) and "duo" in body:
            quality = body["match"]
            if quality not in ("duo", "hold"):
                self.track_id += 1
                self.exchange(b"@{}")
                return
            points = self.duo_targets(body)
        elif isinstance(body, dict):
            if not body["locked"]:
                self.track_id += 1
                self.exchange(b"@{}")
                return
            quality = body["match"]
            points = ({key: m.center for key, m in body["marks"].items()}
                      if quality in ("paired", "flow", "anchor") else {})
        elif not body or hands is None:
            self.track_id += 1
            self.exchange(b"@{}")
            return
        else:
            points = motion_targets(body, hands, outlines)
        age = max(0, round((time.perf_counter()-captured)*1000))
        packet = {"id": self.track_id, "age": age, "points": points, "quality": quality}
        if quality == "skeleton":
            packet["size"] = body["size"]
            if body.get("pelvis"):
                packet["pelvis"] = body["pelvis"]
        self.exchange(b"@" + json.dumps(packet, separators=(",", ":"), allow_nan=False).encode("ascii"))

    def connect(self, app):
        def tick():
            try:
                data = self.snapshot(app.latest)
                self.layers = self.exchange(json.dumps(data, separators=(",", ":")).encode("ascii"))
            except Exception:
                app.failure = traceback.format_exc()
                self.layers = -1
            if self.layers < 0:
                self.disconnected.set()
            else:
                app.root.after(75, tick)

        app.root.after(15, tick)

    def snapshot(self, sample):
        if sample is None:
            return {"state": "loading"}
        body, backend, _, hands, outlines = sample
        if isinstance(body, dict) and "skeleton" in body:
            return self.skeleton_snapshot(body, backend)
        if isinstance(body, dict) and "duo" in body:
            paths = {}
            preview = body if not body.get("candidate") else {"duo": (body["candidate"],)}
            for _, color, lines, _ in self.duo_lines(preview):
                if preview is not body:
                    color = "#9aaec0"
                paths[color] = "".join(f"M{round(a[0])},{round(a[1])}L{round(b[0])},{round(b[1])}"
                                      for a, b in lines)
            targets = self.duo_targets(body)
            proxies = [name for k, p in zip("ab", body["duo"])
                       for name, single in (("hip_"+k, p.hip_proxy), ("shoulder_"+k, p.shoulder_proxy)) if single]
            turn, border, split = body.get("view", (0, False, None))
            route = "局部复查" if split else "旋转复查" if turn else "边缘复查" if border else ""
            return {"state": "duo", "match": body["match"], "backend": backend,
                    "paths": paths, "targets": targets, "proxies": proxies, "view": route,
                    "positions": {k: ("≈ " if k in proxies else "")+f"({round(x)}, {round(y)})"
                                  for k, (x, y) in targets.items()}}
        if isinstance(body, dict):
            return self.pair_snapshot(body, backend)
        if not body:
            return {"state": "search", "backend": backend}
        positions, paths = {}, {}

        def point(p):
            return f"{round(p[0])},{round(p[1])}"

        def line(color, a, b):
            paths.setdefault(color, []).append(f"M{point(a)}L{point(b)}")

        for outline in outlines:
            key = outline.kind
            x, y = outline.center
            positions.setdefault(key, []).append(f"({round(x)}, {round(y)})")
            is_part = key in self.parts
            if self.layers & (1 if is_part else 2):
                color = self.parts[key] if is_part else self.regions[key][1]
                shape = "M" + "L".join(map(point, outline.vertices)) + "Z"
                paths.setdefault(color, []).append(shape)
        if self.layers & 4:
            for a, b in self.limbs:
                if min(body[a][2], body[b][2]) >= 0.5:
                    line("#54ffd4", body[a], body[b])
        if self.layers & 8:
            for hand in (hands or {}).values():
                for chain in self.chains:
                    for a, b in zip(chain, chain[1:]):
                        if hand[a] and hand[b]:
                            line("#6fcaff", hand[a], hand[b])
        from tracking import torso_anchors
        anchors = torso_anchors(body)
        proxies = [k for k, single in zip(("pelvis", "shoulders"), anchors[2:]) if single] if anchors else []
        return {"state": "tracking", "backend": backend, "proxies": proxies,
                "targets": motion_targets(body, hands or {}, outlines),
                "positions": {k: "  ".join(v) for k, v in positions.items()},
                "paths": {k: "".join(v) for k, v in paths.items()}}

    def skeleton_lines(self, body):
        joints = body["skeleton"]
        if not joints:
            return
        for a, b in self.limbs:
            if min(joints[a][2], joints[b][2]) >= .5:
                color = "#f3f6ff" if (a, b) in ((11, 12), (23, 24)) else "#57e5cd" if a%2 else "#6cbaff"
                yield color, joints[a], joints[b]
        points = body["targets"]
        if "sk_shoulders" in points:
            for key in ("sk_nose", "sk_pelvis"):
                if key in points:
                    yield "#e3edf9", points["sk_shoulders"], points[key]

    def draw_skeleton(self, canvas, body, left, top):
        from skeleton_tracking import KEYS, JOINTS
        for color, a, b in self.skeleton_lines(body):
            xy = a[0]-left, a[1]-top, b[0]-left, b[1]-top
            canvas.create_line(*xy, fill="#132932", width=5)
            canvas.create_line(*xy, fill=color, width=3)
        if not body["skeleton"]:
            return
        for i in (*JOINTS.values(), 11, 12, 23, 24):
            x, y, score = body["skeleton"][i]
            if score >= .5:
                x, y = x-left, y-top
                canvas.create_oval(x-3, y-3, x+3, y+3, fill="white", outline="#172b39")
        for shift, color in ((12, "#42cfff"), (8, "#ffb149")):
            idx = (self.layers >> shift) & 15
            if idx < len(KEYS) and KEYS[idx] in body["targets"]:
                x, y = body["targets"][KEYS[idx]]
                x, y = x-left, y-top
                fill = "" if KEYS[idx] in body["proxies"] else color
                canvas.create_oval(x-7, y-7, x+7, y+7, fill=fill, outline="black", width=3)
                canvas.create_oval(x-7, y-7, x+7, y+7, outline=color, width=2)

    def skeleton_snapshot(self, body, backend):
        lines = {}
        for color, a, b in self.skeleton_lines(body):
            lines.setdefault(color, []).append(f"M{round(a[0])},{round(a[1])}L{round(b[0])},{round(b[1])}")
        positions = {key: ("≈ " if key in body["proxies"] else "")+f"({round(x)}, {round(y)})"
                     for key, (x, y) in body["targets"].items()}
        joints = body["skeleton"]
        nodes = [joints[i][:2] for i in (0, 11, 12, 13, 14, 15, 16, 23, 24, 25, 26, 27, 28)
                 if joints and joints[i][2] >= .5]
        return {"state": "skeleton", "match": body["match"], "backend": backend, "nodes": nodes,
                "pelvisValid": bool(body.get("pelvis")),
                "targets": body["targets"], "positions": positions, "proxies": body["proxies"],
                "paths": {key: "".join(values) for key, values in lines.items()}}

    @staticmethod
    def duo_targets(body):
        return {key: value for k, p in zip("ab", body["duo"])
                for key, value in (("hip_"+k, p.hips), ("shoulder_"+k, p.shoulders))}

    def duo_lines(self, body):
        for name, color, pose in zip("AB", ("#ffb149", "#42cfff"), body["duo"]):
            lines = [(pose.joints[i], pose.joints[j]) for i, j in self.limbs
                     if min(pose.joints[i][2], pose.joints[j][2]) >= .5]
            lines.append((pose.hips, pose.shoulders))
            if pose.joints[0][2] >= .5:
                lines.append((pose.joints[0], pose.shoulders))
            yield name, color, lines, pose.hips

    def draw_duo(self, canvas, body, left, top):
        for pose, (name, color, lines, hip) in zip(body["duo"], self.duo_lines(body)):
            for a, b in lines:
                canvas.create_line(a[0]-left, a[1]-top, b[0]-left, b[1]-top,
                                   fill=color, width=3)
            x, y = hip[0]-left, hip[1]-top
            canvas.create_oval(x-5, y-5, x+5, y+5, fill="" if pose.hip_proxy else color,
                               outline=color if pose.hip_proxy else "black", width=2)
            canvas.create_text(x+14, y-11, text=name, fill=color, font=("Arial", 13, "bold"))

    @staticmethod
    def draw_pair(canvas, body, left, top):
        marks = body["marks"]
        if body["match"] in ("paired", "flow", "anchor"):
            a, b = marks["mouth"].center, marks["penis"].center
            canvas.create_line(a[0]-left, a[1]-top, b[0]-left, b[1]-top,
                               fill="#fff4b0", dash=(4, 4), width=2)
        for key, mark in marks.items():
            color = "#ffb149" if key == "mouth" else "#42cfff"
            outline = [(x-left, y-top) for x, y in mark.outline]
            estimated = body.get("estimated") == key or mark.source == "profile"
            if mark.source != "anchor":
                canvas.create_line(outline+[outline[0]], fill=color, width=2, joinstyle="round",
                                   dash=(4, 4) if estimated else ())
            x, y = mark.center[0]-left, mark.center[1]-top
            canvas.create_oval(x-4, y-4, x+4, y+4, fill="" if estimated else color,
                               outline=color if estimated else "black", width=2)

    @staticmethod
    def pair_snapshot(body, backend):
        def point(p):
            return f"{round(p[0])},{round(p[1])}"

        marks = body["marks"]
        paths = {}
        for key, m in marks.items():
            if m.source == "anchor":
                continue
            color = "#ffb149" if key == "mouth" else "#42cfff"
            paths[color] = "M" + "L".join(map(point, m.outline)) + ("Z" if len(m.outline) > 2 else "")
        if body["match"] in ("paired", "flow", "anchor"):
            paths["#fff4b0"] = "M" + point(marks["mouth"].center) + "L" + point(marks["penis"].center)
        return {"state": "pair", "match": body["match"], "backend": backend, "paths": paths,
                "profile": "mouth" in marks and marks["mouth"].source == "profile",
                "local": "penis" in marks and marks["penis"].source == "local",
                "proxies": ["mouth"] if "mouth" in marks and marks["mouth"].source == "profile" else [],
                "estimated": body.get("estimated"),
                "targets": {k: m.center for k, m in marks.items()},
                "positions": {k: f"({round(m.center[0])}, {round(m.center[1])})" for k, m in marks.items()}}
