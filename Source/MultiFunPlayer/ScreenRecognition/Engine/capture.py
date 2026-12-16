"""Read physical-pixel desktop rectangles from the thread doing inference."""
import re

import mss
import numpy as np


class DesktopCapture:
    def __enter__(self):
        self.camera = None
        self.desktop = mss.MSS()
        try:
            self.screens = [(m["left"], m["top"], m["left"] + m["width"], m["top"] + m["height"])
                            for m in self.desktop.monitors[1:]]
            if not self.screens:
                raise RuntimeError("未找到可用的显示器。")
        except Exception:
            self.desktop.close()
            raise
        self.primary = next((s for s in self.screens if s[:2] == (0, 0)), None)
        if self.primary:
            try:
                import dxcam
                primary = re.search(r"Device\[(\d+)\] Output\[(\d+)\][^\n]*Primary:True", dxcam.output_info())
                if primary:
                    self.camera = dxcam.create(device_idx=int(primary[1]), output_idx=int(primary[2]),
                                               output_color="RGB")
            except Exception:
                self.camera = None
        return self

    def read(self, rect, screen):
        if self.camera is not None and screen == self.primary:
            try:
                frame = self.camera.grab(region=rect, new_frame_only=False)
                if frame is not None:
                    return frame, "DXcam"
            except Exception:
                self.camera.release()
                self.camera = None
        left, top, right, bottom = rect
        pixels = self.desktop.grab(dict(left=left, top=top, width=right-left, height=bottom-top))
        return np.ascontiguousarray(np.asarray(pixels)[:, :, 2::-1]), "MSS"

    def __exit__(self, *_):
        try:
            if self.camera is not None:
                self.camera.release()
        finally:
            self.desktop.close()
