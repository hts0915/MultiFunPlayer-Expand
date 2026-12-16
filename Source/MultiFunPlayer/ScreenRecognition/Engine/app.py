"""Windows desktop single-person pose overlay."""
import ctypes
from ctypes import wintypes
from math import hypot
import sys
from threading import Event, Thread
import tkinter as tk
from tkinter import messagebox


win = ctypes.WinDLL("user32", use_last_error=True)
win.GetAncestor.argtypes = (wintypes.HWND, wintypes.UINT)
win.GetAncestor.restype = wintypes.HWND
win.SetWindowDisplayAffinity.argtypes = (wintypes.HWND, wintypes.DWORD)
win.GetWindowLongW.argtypes = (wintypes.HWND, ctypes.c_int)
win.SetWindowLongW.argtypes = (wintypes.HWND, ctypes.c_int, wintypes.LONG)
KEY = "#010203"
REGIONS = {
    "chest": ("胸部", "#ff83a7"),
    "armpit": ("腋下", "#e4b4ff"),
    "abdomen": ("腹部", "#e6cf78"),
    "hips": ("臀部", "#ffae56"),
    "genitals": ("外生殖器", "#ff907e"),
}
BODY_ROWS = (
    (("head", "头部"), ("torso", "躯干"), "#62e5cb"),
    (("left_upper_arm", "左上臂"), ("right_upper_arm", "右上臂"), "#8abaff"),
    (("left_forearm", "左前臂"), ("right_forearm", "右前臂"), "#6edff5"),
    (("left_hand", "左手"), ("right_hand", "右手"), "#b8e8ff"),
    (("left_thigh", "左大腿"), ("right_thigh", "右大腿"), "#b2d88b"),
    (("left_calf", "左小腿"), ("right_calf", "右小腿"), "#72edc1"),
    (("left_foot", "左脚"), ("right_foot", "右脚"), "#bdc7ff"),
)
PART_COLORS = {key: color for a, b, color in BODY_ROWS for key, _ in (a, b)}
LIMBS = ((11, 12), (11, 23), (12, 24), (23, 24), (11, 13), (13, 15),
         (12, 14), (14, 16), (23, 25), (25, 27), (27, 29), (29, 31),
         (27, 31), (24, 26), (26, 28), (28, 30), (30, 32), (28, 32))
HAND_CHAINS = ((0, 1, 2, 3, 4), (5, 6, 7, 8), (9, 10, 11, 12),
               (13, 14, 15, 16), (17, 18, 19, 20), (0, 5, 9, 13, 17, 0))


def torso_markers(xy):
    def midpoint(a, b):
        return tuple((v+w)/2 for v, w in zip(xy[a], xy[b]))

    pelvis = midpoint(23, 24) if 23 in xy and 24 in xy else None
    if 11 not in xy or 12 not in xy:
        return None, pelvis
    sx, sy = midpoint(11, 12)
    if pelvis is not None:
        return (sx+0.3*(pelvis[0]-sx), sy+0.3*(pelvis[1]-sy)), pelvis
    # Upper-body crop: use shoulder width and the direction away from the face.
    # Skip a foreshortened shoulder line or an ambiguous head direction.
    dx, dy = xy[12][0]-xy[11][0], xy[12][1]-xy[11][1]
    width = hypot(dx, dy)
    if 0 in xy and width >= 12:
        head_offset = ((xy[0][0]-sx)*dy - (xy[0][1]-sy)*dx)/width
        if 0.2*width <= abs(head_offset) <= 1.8*width:
            scale = 0.38 if head_offset > 0 else -0.38
            return (sx-dy*scale, sy+dx*scale), None
    return None, None


def layer(root, rect, color):
    x, y, right, bottom = rect
    window = tk.Toplevel(root)
    window.withdraw()
    window.overrideredirect(True)
    window.attributes("-topmost", True)
    window.geometry(f"{right-x}x{bottom-y}+{x}+{y}")
    canvas = tk.Canvas(window, bg=color, highlightthickness=0)
    canvas.pack(fill="both", expand=True)
    return window, canvas


class TrackerApp:
    def __init__(self, root, host=None):
        self.root = root
        self.host = host
        self.window = None
        self.worker = None
        self.closing = False
        self.failure = None
        self.latest = self.drawn = None
        self.show_body = tk.BooleanVar(value=True)
        self.show_regions = tk.BooleanVar(value=True)
        self.show_skeleton = tk.BooleanVar(value=True)
        self.show_hands = tk.BooleanVar(value=True)
        root.protocol("WM_DELETE_WINDOW", self.close)
        root.after_idle(self.start)
        if host:
            root.withdraw()
            host.connect(self)
            return
        self.status = tk.StringVar(value="准备就绪")
        root.title("屏幕骨架跟踪")
        root.configure(bg="#15202c", padx=22, pady=16)
        root.resizable(False, False)
        for label, size, color in [("人体部位跟踪", 17, "white"),
                                   ("区域中心位置  (X, Y)    ·    主屏左上角为原点，单位为像素", 10, "#afc4d0")]:
            tk.Label(root, text=label, font=("Microsoft YaHei UI", size), fg=color,
                     bg="#15202c").pack(anchor="w", pady=(0, 8))
        self.positions = {}
        table = tk.Frame(root, bg="#15202c")
        table.pack(anchor="w", fill="x")
        for row, (left, right, color) in enumerate(BODY_ROWS):
            self.position_cell(table, row, 0, *left, color)
            self.position_cell(table, row, 2, *right, color)
        tk.Frame(root, bg="#314454", height=1).pack(fill="x", pady=9)
        regions = tk.Frame(root, bg="#15202c")
        regions.pack(anchor="w", fill="x")
        for row, (kind, (name, color)) in enumerate(REGIONS.items()):
            self.position_cell(regions, row, 0, kind, name, color, width=33)
        tk.Label(root, text="十字标出局部中心，虚线表示推算边界。", bg="#15202c",
                 fg="#afc4d0", font=("Microsoft YaHei UI", 9)).pack(anchor="w", pady=(7, 4))
        switches = tk.Frame(root, bg="#15202c")
        switches.pack(anchor="w", pady=3)
        for name, option in (("身体轮廓", self.show_body), ("局部轮廓", self.show_regions),
                             ("骨架", self.show_skeleton), ("指节", self.show_hands)):
            tk.Checkbutton(switches, text=name, variable=option, bg="#15202c", fg="white",
                           activebackground="#15202c", activeforeground="#84e8cc", selectcolor="#253847",
                           font=("Microsoft YaHei UI", 10)).pack(side="left", padx=(0, 10))
        self.button = tk.Button(root, text="开始自动跟踪", command=self.start, relief="flat",
                                bg="#84e8cc", fg="#102521", font=("Microsoft YaHei UI", 12),
                                padx=16, pady=6)
        self.button.pack(anchor="w", pady=(6, 10))
        tk.Label(root, textvariable=self.status, bg="#15202c", fg="#afc4d0").pack(anchor="w")

    def position_cell(self, table, row, column, kind, name, color, width=16):
        tk.Label(table, text=name, fg=color, bg="#15202c", anchor="w", width=8,
                 font=("Microsoft YaHei UI", 10, "bold")).grid(row=row, column=column, sticky="w")
        self.positions[kind] = tk.StringVar(value="—")
        tk.Label(table, textvariable=self.positions[kind], fg="white", bg="#15202c",
                 width=width, anchor="w", font=("Consolas", 10)).grid(row=row, column=column+1, sticky="w")

    def clear_window(self):
        if self.window:
            self.window.destroy()
            self.window = None

    def restore(self, status):
        self.clear_window()
        self.root.deiconify()
        self.show_positions(())
        self.button.config(text="开始自动跟踪", command=self.start, state="normal")
        self.status.set(status)

    def start(self):
        if self.worker is not None:
            return
        x, y, w, h = (win.GetSystemMetrics(i) for i in (76, 77, 78, 79))
        rect = (x, y, x+w, y+h)
        self.clear_window()
        if not self.host:
            self.root.deiconify()
            self.root.iconify()
        self.window, self.canvas = layer(self.root, rect, KEY)
        self.window.attributes("-transparentcolor", KEY)
        self.window.deiconify()
        self.window.update_idletasks()
        hwnd = win.GetAncestor(self.window.winfo_id(), 2)
        styles = win.GetWindowLongW(hwnd, -20)
        win.SetWindowLongW(hwnd, -20, styles | 0x80000 | 0x20 | 0x08000000)
        if not win.SetWindowDisplayAffinity(hwnd, 0x11):
            if self.host:
                self.failure = "覆盖层初始化失败"
                self.root.destroy()
                return
            self.restore("覆盖层初始化失败")
            messagebox.showerror("无法排除覆盖层", str(ctypes.WinError(ctypes.get_last_error())))
            return
        self.left, self.top = x, y
        self.latest = self.drawn = None
        self.failure = None
        self.stop = Event()
        if not self.host:
            self.button.config(text="停止跟踪   F8", command=self.end)
            self.status.set("正在加载姿态模型…")

        def run():
            try:
                if self.host:
                    self.host.track(self.stop, self.publish)
                else:
                    from tracking import track
                    track(self.stop, self.publish)
            except Exception as exc:
                self.failure = str(exc) or type(exc).__name__

        self.worker = Thread(target=run)
        self.worker.start()
        self.poll()

    def publish(self, points, backend, timestamp, hands=None, outlines=()):
        self.latest = (points, backend, timestamp, hands, outlines)
        if self.host and not self.stop.is_set():
            self.host.measure(self.latest)

    def poll(self):
        if not self.worker.is_alive():
            self.worker = None
            if self.closing or self.host:
                self.root.destroy()
                return
            self.restore("跟踪出错" if self.failure else "已停止跟踪")
            if self.failure:
                messagebox.showerror("跟踪出错", self.failure)
            return
        if self.host:
            if self.host.disconnected.is_set() and not self.stop.is_set():
                self.end()
            if self.host.layers != self.host.applied:
                self.host.applied = self.host.layers
                for bit, layer_var in enumerate((self.show_body, self.show_regions,
                                                 self.show_skeleton, self.show_hands)):
                    layer_var.set(bool(self.host.applied & (1 << bit)))
                self.drawn = None
        if win.GetAsyncKeyState(0x77) & 0x8000 and not self.stop.is_set():
            self.end()
        sample = self.latest
        if self.window and sample is not None and sample is not self.drawn:
            self.drawn = sample
            points, backend, _, hands, outlines = sample
            self.draw(points, hands, outlines)
            if not self.host:
                self.show_positions(outlines)
                self.status.set(("正在跟踪" if points else "正在寻找人物") + "  ·  " + backend)
        self.root.after(8, self.poll)

    def show_positions(self, outlines):
        locations = {}
        for outline in outlines:
            x, y = outline.center
            locations.setdefault(outline.kind, []).append(f"({round(x)}, {round(y)})")
        for kind, value in self.positions.items():
            label = "  ".join(locations.get(kind, [])) or "—"
            if value.get() != label:
                value.set(label)

    def draw_outline(self, outline):
        tag = outline.kind + "_outline"
        vertices = [(x-self.left, y-self.top) for x, y in outline.vertices]
        vertices.append(vertices[0])
        if outline.kind in PART_COLORS:
            self.canvas.create_line(vertices, fill=PART_COLORS[outline.kind], width=2,
                                    tags=(tag,), joinstyle="round")
            return
        color = REGIONS[outline.kind][1]
        # Render each continuous run as one line so dashed arcs have even spacing.
        start = 0
        for i, supported in enumerate(outline.supported):
            if i+1 < len(outline.supported) and outline.supported[i+1] == supported:
                continue
            self.canvas.create_line(vertices[start:i+2], fill=color, width=2, tags=(tag,),
                                    dash=() if supported else (3, 4), joinstyle="round")
            start = i+1
        x, y = outline.center[0]-self.left, outline.center[1]-self.top
        for ink, width in (("#172b39", 4), (color, 2)):
            self.canvas.create_line(x-5, y, x+5, y, fill=ink, width=width, tags=(tag,))
            self.canvas.create_line(x, y-5, x, y+5, fill=ink, width=width, tags=(tag,))

    def draw(self, points, hands, outlines):
        c = self.canvas
        c.delete("all")
        if self.host and isinstance(points, dict):
            if "skeleton" in points:
                if self.show_skeleton.get():
                    self.host.draw_skeleton(c, points, self.left, self.top)
            elif "duo" in points:
                if self.show_skeleton.get():
                    self.host.draw_duo(c, points, self.left, self.top)
            elif self.show_regions.get():
                self.host.draw_pair(c, points, self.left, self.top)
            return
        if not points:
            return
        if self.show_body.get():
            for outline in outlines:
                if outline.kind in PART_COLORS:
                    self.draw_outline(outline)
        xy = {i: (x-self.left, y-self.top) for i, (x, y, score) in enumerate(points) if score >= 0.5}
        regions = [o for o in outlines if o.kind in REGIONS]
        if self.show_skeleton.get():
            self.draw_skeleton(xy, points, regions)
        if self.show_regions.get():
            for outline in regions:
                self.draw_outline(outline)
        if self.show_hands.get():
            self.draw_hands(xy, points, hands)

    def draw_skeleton(self, xy, points, outlines):
        c = self.canvas
        if all(i in xy for i in (0, 11, 12)):
            xy[33] = tuple((a+b)/2 for a, b in zip(xy[11], xy[12]))
        for a, b in (*LIMBS, (0, 33)):
            if a in xy and b in xy:
                c.create_line(*xy[a], *xy[b], fill="#172b39", width=5)
                c.create_line(*xy[a], *xy[b], fill="#54ffd4", width=3)
        for i in (0, 11, 12, 13, 14, 15, 16, 23, 24, 25, 26, 27, 28, 31, 32):
            if i in xy:
                x, y = xy[i]
                c.create_oval(x-3, y-3, x+3, y+3, fill="white", outline="#172b39")

        chest, pelvis = torso_markers({i: xy[i] for i in (0, 11, 12, 23, 24)
                                       if i in xy and points[i][2] >= 0.7})
        if chest and pelvis and not outlines:
            c.create_line(*chest, *pelvis, fill="#ffd16d", dash=(3, 4))
        for name, point in (("chest", chest), ("pelvis", pelvis)):
            kind = "chest" if name == "chest" else "hips"
            if point is not None and not any(o.kind == kind for o in outlines):
                x, y = point
                c.create_oval(x-4, y-4, x+4, y+4, fill="#ffd16d", outline="#463919", tags=(name,))

    def draw_hands(self, xy, points, hands):
        c = self.canvas
        hands = hands or {}
        for wrist in (15, 16):
            if wrist not in xy or wrist in hands:
                continue
            for tip in (wrist+2, wrist+4, wrist+6):
                if tip in xy and points[tip][2] >= 0.55:
                    c.create_line(*xy[wrist], *xy[tip], fill="#7babc4", dash=(3, 3),
                                  width=2, tags=("rough_hand",))
        for hand in hands.values():
            joints = [(p[0]-self.left, p[1]-self.top) if p else None for p in hand]
            for chain in HAND_CHAINS:
                for a, b in zip(chain, chain[1:]):
                    if joints[a] and joints[b]:
                        c.create_line(*joints[a], *joints[b], fill="#6fcaff", width=2, tags=("hand",))
            for joint in joints:
                if joint:
                    x, y = joint
                    c.create_oval(x-2, y-2, x+2, y+2, fill="#b8e8ff", outline="", tags=("finger_joint",))

    def end(self):
        self.stop.set()
        self.clear_window()
        if self.host:
            self.host.exchange(b"@{}")
            return
        self.root.deiconify()
        self.button.config(state="disabled")
        self.status.set("正在停止…")

    def close(self):
        if self.worker is None:
            self.root.destroy()
        else:
            self.closing = True
            self.end()


if __name__ == "__main__":
    if sys.getwindowsversion().build < 19041:
        sys.exit("本程序需要 Windows 10 2004 或更新版本")
    win.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    root = tk.Tk()
    application = TrackerApp(root)
    if len(sys.argv) in (3, 4, 7) and sys.argv[1] == "--self-test":
        from package_check import verify
        sys.exit(verify(application, *sys.argv[2:]))
    root.mainloop()
