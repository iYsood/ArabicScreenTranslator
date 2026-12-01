# -*- coding: utf-8 -*-
"""
طبقة العرض: نافذة Windows شفافة بكل بكسل (UpdateLayeredWindow) + رسم عربي صحيح من اليمين لليسار.

ليش؟
- الطريقة القديمة (لون شفافية في Tk) تعطي صناديق معتمة 100% تخرب شكل اللعبة/الفيلم.
  هنا كل بكسل له شفافيته، فنقدر نسوي خلفية "زجاجية" خفيفة.
- الرسم بـPillow + raqm/fribidi: تشكيل الحروف العربية واتجاه RTL صحيح حتى لو فيه
  كلمات إنجليزية أو أرقام بنص الجملة.
"""
import ctypes
import ctypes.wintypes as wt
import threading

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
kernel32 = ctypes.windll.kernel32

WS_POPUP = 0x80000000
WS_EX_LAYERED = 0x80000
WS_EX_TRANSPARENT = 0x20
WS_EX_TOOLWINDOW = 0x80
WS_EX_NOACTIVATE = 0x8000000
WS_EX_TOPMOST = 0x8
WDA_EXCLUDEFROMCAPTURE = 0x11
ULW_ALPHA = 2
AC_SRC_OVER, AC_SRC_ALPHA = 0, 1
SW_HIDE, SW_SHOWNOACTIVATE = 0, 4
HWND_TOPMOST = wt.HWND(-1)
SWP_NOMOVE, SWP_NOSIZE, SWP_NOACTIVATE = 0x2, 0x1, 0x10

LRESULT = ctypes.c_ssize_t
WNDPROC = ctypes.WINFUNCTYPE(LRESULT, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)


class WNDCLASSEXW(ctypes.Structure):
    _fields_ = [("cbSize", wt.UINT), ("style", wt.UINT), ("lpfnWndProc", WNDPROC),
                ("cbClsExtra", ctypes.c_int), ("cbWndExtra", ctypes.c_int),
                ("hInstance", wt.HINSTANCE), ("hIcon", wt.HICON), ("hCursor", wt.HANDLE),
                ("hbrBackground", wt.HBRUSH), ("lpszMenuName", wt.LPCWSTR),
                ("lpszClassName", wt.LPCWSTR), ("hIconSm", wt.HICON)]


class BLENDFUNCTION(ctypes.Structure):
    _fields_ = [("BlendOp", ctypes.c_ubyte), ("BlendFlags", ctypes.c_ubyte),
                ("SourceConstantAlpha", ctypes.c_ubyte), ("AlphaFormat", ctypes.c_ubyte)]


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG),
                ("biYPelsPerMeter", wt.LONG), ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]


user32.DefWindowProcW.restype = LRESULT
user32.DefWindowProcW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.CreateWindowExW.restype = wt.HWND
user32.CreateWindowExW.argtypes = [wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ctypes.c_int,
                                   ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.HWND, wt.HMENU,
                                   wt.HINSTANCE, wt.LPVOID]
user32.RegisterClassExW.argtypes = [ctypes.POINTER(WNDCLASSEXW)]
user32.UpdateLayeredWindow.argtypes = [wt.HWND, wt.HDC, ctypes.POINTER(wt.POINT),
                                       ctypes.POINTER(wt.SIZE), wt.HDC, ctypes.POINTER(wt.POINT),
                                       wt.COLORREF, ctypes.POINTER(BLENDFUNCTION), wt.DWORD]
user32.ShowWindow.argtypes = [wt.HWND, ctypes.c_int]
user32.SetWindowPos.argtypes = [wt.HWND, wt.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                                ctypes.c_int, wt.UINT]
user32.SetWindowDisplayAffinity.argtypes = [wt.HWND, wt.DWORD]
user32.GetDC.restype = wt.HDC
user32.GetDC.argtypes = [wt.HWND]
user32.ReleaseDC.argtypes = [wt.HWND, wt.HDC]
gdi32.CreateCompatibleDC.restype = wt.HDC
gdi32.CreateCompatibleDC.argtypes = [wt.HDC]
gdi32.CreateDIBSection.restype = wt.HBITMAP
gdi32.CreateDIBSection.argtypes = [wt.HDC, ctypes.POINTER(BITMAPINFOHEADER), wt.UINT,
                                   ctypes.POINTER(ctypes.c_void_p), wt.HANDLE, wt.DWORD]
gdi32.SelectObject.restype = wt.HGDIOBJ
gdi32.SelectObject.argtypes = [wt.HDC, wt.HGDIOBJ]
gdi32.DeleteObject.argtypes = [wt.HGDIOBJ]
gdi32.DeleteDC.argtypes = [wt.HDC]
kernel32.GetModuleHandleW.restype = wt.HMODULE

_CLASS = "ArabicScreenTranslatorLayer"
_wndproc = WNDPROC(lambda h, m, w, l: user32.DefWindowProcW(h, m, w, l))   # مرجع ثابت
_registered = False


def _register():
    global _registered
    if _registered:
        return
    wc = WNDCLASSEXW()
    wc.cbSize = ctypes.sizeof(WNDCLASSEXW)
    wc.lpfnWndProc = _wndproc
    wc.hInstance = kernel32.GetModuleHandleW(None)
    wc.lpszClassName = _CLASS
    user32.RegisterClassExW(ctypes.byref(wc))
    _registered = True


class LayeredWindow:
    """نافذة شفافة، ما تستقبل الماوس، وما تظهر في لقطات الشاشة (فالـOCR ما يقرأ ترجمتنا).
    لازم تُستخدم من الخيط الرئيسي (خيط Tk)."""

    def __init__(self, exclude_from_capture=True):
        _register()
        ex = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST
        self.hwnd = user32.CreateWindowExW(ex, _CLASS, "", WS_POPUP, 0, 0, 1, 1,
                                           None, None, kernel32.GetModuleHandleW(None), None)
        if exclude_from_capture:
            user32.SetWindowDisplayAffinity(self.hwnd, WDA_EXCLUDEFROMCAPTURE)
        self.visible = False

    def show(self, img: Image.Image, x: int, y: int):
        """img بصيغة RGBA عادية؛ نحولها لـBGRA مضروبة بالشفافية (premultiplied) كما يطلب Windows."""
        w, h = img.size
        if w <= 0 or h <= 0:
            return self.hide()
        a = np.asarray(img.convert("RGBA"), dtype=np.uint16)
        alpha = a[..., 3:4]
        bgra = np.empty((h, w, 4), np.uint8)
        bgra[..., :3] = (a[..., 2::-1] * alpha // 255).astype(np.uint8)
        bgra[..., 3] = alpha[..., 0]

        screen = user32.GetDC(None)
        mem = gdi32.CreateCompatibleDC(screen)
        bi = BITMAPINFOHEADER(biSize=ctypes.sizeof(BITMAPINFOHEADER), biWidth=w, biHeight=-h,
                              biPlanes=1, biBitCount=32, biCompression=0)
        bits = ctypes.c_void_p()
        hbmp = gdi32.CreateDIBSection(mem, ctypes.byref(bi), 0, ctypes.byref(bits), None, 0)
        try:
            if not hbmp:
                return
            ctypes.memmove(bits, bgra.ctypes.data, w * h * 4)
            old = gdi32.SelectObject(mem, hbmp)
            blend = BLENDFUNCTION(AC_SRC_OVER, 0, 255, AC_SRC_ALPHA)
            user32.UpdateLayeredWindow(self.hwnd, screen, ctypes.byref(wt.POINT(int(x), int(y))),
                                       ctypes.byref(wt.SIZE(w, h)), mem, ctypes.byref(wt.POINT(0, 0)),
                                       0, ctypes.byref(blend), ULW_ALPHA)
            gdi32.SelectObject(mem, old)
        finally:
            if hbmp:
                gdi32.DeleteObject(hbmp)
            gdi32.DeleteDC(mem)
            user32.ReleaseDC(None, screen)
        if not self.visible:
            user32.ShowWindow(self.hwnd, SW_SHOWNOACTIVATE)
            self.visible = True
        user32.SetWindowPos(self.hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)

    def hide(self):
        if self.visible:
            user32.ShowWindow(self.hwnd, SW_HIDE)
            self.visible = False

    def raise_top(self):
        """نرجعها فوق الكل (بعض الألعاب تحط نفسها topmost وتغطينا)."""
        if self.visible:
            user32.SetWindowPos(self.hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)


# =====================================================================
#  الرسم
# =====================================================================
FONT_DIR = r"C:\Windows\Fonts"
FONT_REGULAR = "seguisb.ttf"     # Segoe UI Semibold: عربي واضح ومقروء
FONT_BOLD = "segoeuib.ttf"

GREEN = (34, 197, 94)
RED = (239, 68, 68)
TEXT = (255, 255, 255, 255)


class Style:
    """إعدادات الشكل (تتغير من لوحة الخيارات مباشرة)."""

    def __init__(self, glass=True, dim=35, font_scale=100):
        self.glass = glass            # خلفية زجاجية: تمويه اللي ورا النص بدل لون معتم
        self.dim = dim                # قوة التعتيم 0-90%
        self.font_scale = font_scale  # حجم الخط 80-150%


class Renderer:
    def __init__(self):
        self._fonts = {}
        self._lock = threading.Lock()     # FreeType ما يحب خيطين بنفس الوقت

    def font(self, size, bold=False):
        key = (int(size), bold)
        f = self._fonts.get(key)
        if f is None:
            name = FONT_BOLD if bold else FONT_REGULAR
            try:
                f = ImageFont.truetype(f"{FONT_DIR}\\{name}", int(size),
                                       layout_engine=ImageFont.Layout.RAQM)
            except Exception:
                f = ImageFont.truetype(f"{FONT_DIR}\\tahoma.ttf", int(size))
            self._fonts[key] = f
        return f

    # ---------- نص عربي ----------
    @staticmethod
    def _len(font, text):
        return font.getlength(text, direction="rtl", language="ar")

    def wrap(self, text, font, max_w):
        """تقسيم الأسطر بالكلمات (الترتيب المنطقي)، وكل سطر يُرسم RTL."""
        words = text.split()
        lines, cur = [], ""
        for w in words:
            cand = (cur + " " + w).strip()
            if cur and self._len(font, cand) > max_w:
                lines.append(cur)
                cur = w
            else:
                cur = cand
        if cur:
            lines.append(cur)
        return lines or [""]

    def _text_block(self, draw, lines, font, x_right, x_center, y, line_h, align, stroke):
        for i, ln in enumerate(lines):
            yy = y + i * line_h
            if align == "center":
                draw.text((x_center, yy), ln, font=font, fill=TEXT, anchor="ma", direction="rtl",
                          language="ar", stroke_width=stroke, stroke_fill=(0, 0, 0, 170))
            else:
                draw.text((x_right, yy), ln, font=font, fill=TEXT, anchor="ra", direction="rtl",
                          language="ar", stroke_width=stroke, stroke_fill=(0, 0, 0, 170))

    # ---------- خلفية الصندوق ----------
    @staticmethod
    def _background(bg_src, box, w, h, style, radius):
        """bg_src: صورة الشاشة اللي ورا الصندوق (PIL RGB) أو None."""
        tint = int(255 * style.dim / 100)
        if style.glass and bg_src is not None:
            # تمويه سريع: نصغّر ×8، نموّه، نكبّر = يخفي الإنجليزي ويحافظ على ألوان المشهد
            # لو الصندوق طالع برا الصورة الملتقطة: نقص الجزء الموجود ونمدّه (بعد التمويه ما يبان)
            bx0, by0 = max(0, box[0]), max(0, box[1])
            bx1, by1 = min(bg_src.width, box[2]), min(bg_src.height, box[3])
            if bx1 - bx0 < 4 or by1 - by0 < 4:
                bx0, by0, bx1, by1 = 0, 0, bg_src.width, bg_src.height
            crop = bg_src.crop((bx0, by0, bx1, by1))
            sw, sh = max(1, w // 8), max(1, h // 8)
            small = crop.resize((sw, sh), Image.BILINEAR).filter(ImageFilter.GaussianBlur(1.6))
            layer = small.resize((w, h), Image.BILINEAR).convert("RGBA")
            dark = Image.new("RGBA", (w, h), (8, 10, 16, max(tint, 60)))
            layer = Image.alpha_composite(layer, dark)
        else:
            # بدون زجاج: لون شبه معتم (لازم يغطي الإنجليزي اللي تحته وإلا يتداخل مع العربي)
            layer = Image.new("RGBA", (w, h), (8, 10, 16, int(190 + style.dim * 0.7)))
        mask = Image.new("L", (w, h), 0)
        ImageDraw.Draw(mask).rounded_rectangle((0, 0, w - 1, h - 1), radius, fill=255)
        out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        out.paste(layer, (0, 0), mask)
        # حد رفيع فاتح يميّز الصندوق بدون ما يكون ثقيل (طبقة منفصلة + دمج = بدون ثقوب)
        edge = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        ImageDraw.Draw(edge).rounded_rectangle((0, 0, w - 1, h - 1), radius,
                                               outline=(255, 255, 255, 46), width=1)
        return Image.alpha_composite(out, edge)

    # ---------- تركيب كل الصناديق في صورة وحدة ----------
    def compose(self, blocks, bg_src, bg_origin, style, limits):
        """blocks: قائمة فيها x0,y0,x1,y1,lh,ar,(sub) بإحداثيات الشاشة.
        bg_origin: إحداثيات أعلى يسار bg_src على الشاشة. limits: حدود الشاشة (l,t,r,b).
        يرجع (صورة RGBA, x, y) أو None."""
        with self._lock:
            tiles = [t for t in (self._tile(b, bg_src, bg_origin, style, limits) for b in blocks) if t]
        if not tiles:
            return None
        x0 = min(t[1] for t in tiles); y0 = min(t[2] for t in tiles)
        x1 = max(t[1] + t[0].width for t in tiles); y1 = max(t[2] + t[0].height for t in tiles)
        canvas = Image.new("RGBA", (x1 - x0, y1 - y0), (0, 0, 0, 0))
        for img, x, y in tiles:
            canvas.alpha_composite(img, (x - x0, y - y0))
        return canvas, x0, y0

    def _tile(self, b, bg_src, bg_origin, style, limits):
        ar = (b.get("ar") or "").strip()
        if not ar:
            return None
        sub = b.get("sub")
        L, T, R, B = limits
        sc = style.font_scale / 100
        ex0, ey0, ex1, ey1 = b["x0"], b["y0"], b["x1"], b["y1"]
        ew, eh = max(20, ex1 - ex0), max(12, ey1 - ey0)
        lh = b.get("lh", eh)
        if sub:
            size = max(20, min(lh * 0.95, 54)) * sc
            font = self.font(size, bold=True)
            max_w = min((R - L) * 0.8, max(ew, self._len(font, ar) + 4))
            padx, pady = size * 0.6, size * 0.28
        else:
            size = max(13, min(lh * 0.92, 34)) * sc
            font = self.font(size)
            single = len(b.get("lines", [1])) == 1
            max_w = max(ew, min(self._len(font, ar) + 4, ew * 2.2 + 30, 900)) if single else ew
            padx, pady = max(5, size * 0.35), max(3, size * 0.18)
        # نصغر الخط لين يدخل بالارتفاع المتاح (مع سماحية) بدل ما يغطي نصف الشاشة
        for _ in range(12):
            lines = self.wrap(ar, font, max_w)
            asc, desc = font.getmetrics()
            line_h = int((asc + desc) * 1.12)
            th = line_h * len(lines)
            if sub or th <= eh + lh * 0.9 or size <= 12:
                break
            size -= 1
            font = self.font(size)
        tw = max(self._len(font, ln) for ln in lines)
        stroke = max(1, int(size / 18))
        w = int(max(ew, tw) + 2 * padx)
        h = int(max(eh, th) + 2 * pady)
        if sub:
            cx = (ex0 + ex1) / 2
            x = int(cx - w / 2)
            y = int((ey0 + ey1) / 2 - h / 2)
        else:
            x = int(ex1 + padx - w)     # RTL: نثبّت الصندوق على الحافة اليمنى للنص الأصلي ويتمدد يسار
            y = int(ey0 - pady)
        # نخليه داخل الشاشة
        w, h = min(w, R - L), min(h, B - T)
        x = max(L, min(x, R - w)); y = max(T, min(y, B - h))
        radius = int(min(14, size * 0.5))
        box = None
        if bg_src is not None:
            ox, oy = bg_origin
            box = (x - ox, y - oy, x - ox + w, y - oy + h)
        img = self._background(bg_src, box, w, h, style, radius)
        txt = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        ty = (h - th) / 2 + (line_h - (asc + desc)) / 2
        self._text_block(ImageDraw.Draw(txt), lines, font, w - padx, w / 2, ty, line_h,
                         "center" if sub else "right", stroke)
        return Image.alpha_composite(img, txt), x, y

    # ---------- إشعار صغير (حالة/تنبيه) ----------
    def toast(self, text, state=None):
        """state: True = أخضر (مفعّل)، False = أحمر (متوقف)، None = بدون نقطة."""
        with self._lock:
            f = self.font(19)
            tw = self._len(f, text)
            asc, desc = f.getmetrics()
            dot = 14 if state is not None else 0
            w = int(tw + 48 + (dot + 12 if dot else 0))
            h = int(asc + desc + 24)
            img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
            d = ImageDraw.Draw(img)
            d.rounded_rectangle((0, 0, w - 1, h - 1), h // 2, fill=(14, 16, 24, 232),
                                outline=(255, 255, 255, 40), width=1)
            right = w - 24
            if dot:
                col = GREEN if state else RED
                cy = h / 2
                d.ellipse((right - dot, cy - dot / 2, right, cy + dot / 2), fill=col + (255,))
                ring = Image.new("RGBA", (w, h), (0, 0, 0, 0))
                ImageDraw.Draw(ring).ellipse((right - dot - 4, cy - dot / 2 - 4, right + 4, cy + dot / 2 + 4),
                                             outline=col + (90,), width=2)
                img.alpha_composite(ring)
                d = ImageDraw.Draw(img)
                right -= dot + 12
            d.text((right, h / 2), text, font=f, fill=TEXT, anchor="rm", direction="rtl", language="ar")
            return img
