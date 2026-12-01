# -*- coding: utf-8 -*-
"""لوحة الخيارات: تصميم داكن، ترتيب من اليمين لليسار، أخضر = مفعّل / أحمر = متوقف."""
import ctypes
import tkinter as tk

from PIL import Image, ImageDraw, ImageTk

from overlay import Renderer

BG = "#0e1016"
CARD = "#161922"
CARD_HI = "#1c2030"
LINE = "#262b3a"
FG = "#eef0f6"
MUTED = "#8a92a8"
ON = "#22c55e"
ON_DIM = "#123a24"
OFF = "#ef4444"
OFF_DIM = "#3a1719"
ACCENT = "#60a5fa"
DISABLED = "#4b5263"
FONT = "Segoe UI"


def _hex(c):
    c = c.lstrip("#")
    return tuple(int(c[i:i + 2], 16) for i in (0, 2, 4))


def _round_rect(cv, x0, y0, x1, y1, r, **kw):
    pts = [x0 + r, y0, x1 - r, y0, x1, y0, x1, y0 + r, x1, y1 - r, x1, y1,
           x1 - r, y1, x0 + r, y1, x0, y1, x0, y1 - r, x0, y0 + r, x0, y0]
    return cv.create_polygon(pts, smooth=True, **kw)


class RtlText:
    """Tk ما يرتب النص المختلط (عربي + إنجليزي) من اليمين لليسار،
    فنرسم كل نص عربي بمحرك raqm (نفس محرك الترجمة) كصورة حادة."""

    def __init__(self, root):
        self.r = Renderer()
        self.scale = root.winfo_fpixels("1i") / 72.0     # نقاط -> بكسل حسب دقة الشاشة
        self.cache = {}

    def image(self, text, pt, color, bg, bold=False, underline=False):
        key = (text, pt, color, bg, bold, underline)
        img = self.cache.get(key)
        if img is None:
            size = max(9, round(pt * self.scale))
            f = self.r.font(size, bold)
            asc, desc = f.getmetrics()
            w = int(self.r._len(f, text)) + 4
            h = asc + desc + 2
            im = Image.new("RGB", (max(w, 1), h), _hex(bg))
            d = ImageDraw.Draw(im)
            d.text((w - 2, 1), text, font=f, fill=_hex(color), anchor="ra", direction="rtl",
                   language="ar")
            if underline:
                d.line((2, h - 2, w - 2, h - 2), fill=_hex(color), width=1)
            img = self.cache[key] = ImageTk.PhotoImage(im)
        return img

    def label(self, parent, text, pt=11, color=FG, bg=CARD, bold=False, **kw):
        lbl = tk.Label(parent, bg=bg, bd=0, **kw)
        self.set(lbl, text, pt, color, bg, bold)
        return lbl

    def set(self, lbl, text, pt=11, color=FG, bg=CARD, bold=False, underline=False):
        img = self.image(text, pt, color, bg, bold, underline)
        lbl.configure(image=img)
        lbl.image = img


class Slider(tk.Canvas):
    """شريط تمرير RTL: القيمة تزيد كل ما رحت يسار، والجزء المعبّى يبدأ من اليمين."""
    W, H = 240, 26

    def __init__(self, parent, lo, hi, command, bg=CARD):
        super().__init__(parent, width=self.W, height=self.H, bg=bg, highlightthickness=0,
                         bd=0, cursor="hand2")
        self.lo, self.hi, self.command, self.value = lo, hi, command, lo
        for ev in ("<Button-1>", "<B1-Motion>"):
            self.bind(ev, self._drag)
        self.bind("<ButtonRelease-1>", lambda e: self.command(self.value, True))

    def _x(self, v):
        pad = self.H / 2
        return self.W - pad - (v - self.lo) / (self.hi - self.lo) * (self.W - 2 * pad)

    def _drag(self, e):
        pad = self.H / 2
        frac = (self.W - pad - e.x) / (self.W - 2 * pad)
        v = int(round(self.lo + max(0.0, min(1.0, frac)) * (self.hi - self.lo)))
        if v != self.value:
            self.set(v)
            self.command(v, False)

    def set(self, v):
        self.value = int(v)
        self.delete("all")
        cy, pad, x = self.H / 2, self.H / 2, self._x(self.value)
        self.create_line(pad, cy, self.W - pad, cy, fill="#2a2f40", width=6, capstyle="round")
        self.create_line(x, cy, self.W - pad, cy, fill=ACCENT, width=6, capstyle="round")
        self.create_oval(x - 9, cy - 9, x + 9, cy + 9, fill="#ffffff", outline=ACCENT, width=2)


class Switch(tk.Canvas):
    """مفتاح تشغيل/تعطيل: أخضر والزر يسار = مفعّل (اتجاه RTL)، أحمر والزر يمين = متوقف."""
    W, H = 58, 30

    def __init__(self, parent, command, bg=CARD):
        super().__init__(parent, width=self.W, height=self.H, bg=bg, highlightthickness=0,
                         bd=0, cursor="hand2")
        self.command = command
        self.value = False
        self.enabled = True
        self.bind("<Button-1>", self._click)

    def _click(self, _):
        if self.enabled:
            self.command(not self.value)

    def set(self, value, enabled=True):
        self.value, self.enabled = bool(value), enabled
        self.delete("all")
        w, h = self.W, self.H
        if not enabled:
            track, edge, knob_x = "#232733", DISABLED, w - h / 2
        elif self.value:
            track, edge, knob_x = ON, ON, h / 2
        else:
            track, edge, knob_x = OFF_DIM, OFF, w - h / 2
        _round_rect(self, 1, 1, w - 1, h - 1, h / 2 - 1, fill=track, outline=edge, width=2)
        r = h / 2 - 5
        self.create_oval(knob_x - r, h / 2 - r, knob_x + r, h / 2 + r,
                         fill="#ffffff" if enabled else "#6b7280", outline="")
        self.configure(cursor="hand2" if enabled else "arrow")


class Panel:
    def __init__(self, app):
        self.app = app
        self.win = None
        self.rows = {}

    # ---------- بناء النافذة ----------
    def show(self):
        if self.win is None:
            self._build()
        self.refresh()
        w = self.win
        w.deiconify()
        # نجيبها قدام كل النوافذ حتى لو البرنامج بالخلفية (topmost لحظة ثم نرجعه عادي)
        w.attributes("-topmost", True)
        w.lift()
        w.after(150, lambda: w.attributes("-topmost", False))
        try:
            u = ctypes.windll.user32
            u.SetForegroundWindow.argtypes = [ctypes.c_void_p]
            u.SetForegroundWindow(ctypes.c_void_p(self._hwnd()))
        except Exception:
            pass
        w.focus_force()

    def hide(self):
        if self.win is not None:
            self.win.withdraw()

    def visible(self):
        return self.win is not None and self.win.state() == "normal"

    def _hwnd(self):
        return int(self.win.wm_frame(), 16)

    def in_front(self):
        """مفتوحة وهي النافذة اللي قدامك الحين؟"""
        if not self.visible():
            return False
        u = ctypes.windll.user32
        u.GetForegroundWindow.restype = ctypes.c_void_p
        return u.GetForegroundWindow() == self._hwnd()

    def _build(self):
        w = tk.Toplevel(self.app.root)
        self.t = RtlText(w)
        w.title("مترجم الشاشة")
        w.configure(bg=BG)
        w.resizable(False, False)
        w.protocol("WM_DELETE_WINDOW", self.hide)
        w.bind("<Escape>", lambda e: self.hide())
        self.win = w

        # العنوان + الحالة العامة
        head = tk.Frame(w, bg=BG)
        head.pack(fill="x", padx=22, pady=(20, 4))
        self.t.label(head, "مترجم الشاشة الفوري", 17, FG, BG, True).pack(side="right")
        self.status_box = tk.Frame(head, bg=CARD)
        self.status_box.pack(side="left")
        self.status = tk.Label(self.status_box, bg=CARD, bd=0)
        self.status.pack(padx=12, pady=5)
        self.t.label(w, "من الإنجليزي للعربي — يقرأ النص الظاهر بالشاشة ويترجمه فوقه", 10, MUTED, BG
                     ).pack(anchor="e", padx=22, pady=(0, 8))

        self._section("أوضاع الترجمة")
        self._row("sub", "ترجمة الأفلام والفيديو", "يتابع الترجمة أسفل الشاشة ويترجمها أول بأول",
                  "Ctrl+Alt+S", self.app.toggle_subtitles)
        self._row("live", "الوضع المباشر", "يتابع الشاشة كاملة ويحدّث الترجمة تلقائيًا",
                  "Ctrl+Alt+L", self.app.toggle_live)

        self._section("مصادر الترجمة")
        self._row("google", "ترجمة Google عبر الإنترنت", "أدق؛ عند إيقافه يشتغل المترجم المحلي فقط",
                  None, lambda v: self.app.set_option("google", v))
        self._row("ai", "تحسين بالذكاء الاصطناعي", "يحسّن Claude الترجمة بالخلفية عبر اشتراكك",
                  None, lambda v: self.app.set_option("ai", v))

        self._section("الشكل")
        self._row("glass", "خلفية زجاجية", "تموّه اللي ورا النص بدل لون معتم، فيبقى شكل اللعبة",
                  None, lambda v: self.app.set_option("glass", v))
        self._slider("dim", "قوة التعتيم", 0, 90, "%")
        self._slider("font_scale", "حجم الخط", 80, 150, "%")
        self._row("show_panel", "فتح هذي اللوحة عند التشغيل", "تقدر تفتحها بأي وقت بـ Ctrl+Alt+O",
                  None, lambda v: self.app.set_option("show_panel", v))

        # أزرار سريعة
        bar = tk.Frame(w, bg=BG)
        bar.pack(fill="x", padx=22, pady=(14, 8))
        self._button(bar, "ترجم الشاشة الآن", self._do(self.app.translate_screen), ACCENT, "#0b1220")
        self._button(bar, "حدد منطقة", self._do(self.app.translate_region))
        self._button(bar, "مكان ترجمة الأفلام", self._do(self.app.pick_subtitle_area))

        foot = tk.Frame(w, bg=BG)
        foot.pack(fill="x", padx=22, pady=(4, 18))
        self.t.label(foot, "Esc يخفي الترجمة  •  Ctrl+Alt+T ترجمة الشاشة  •  Ctrl+Alt+Q إغلاق", 9,
                     MUTED, BG).pack(side="right")
        q = tk.Label(foot, bg=BG, bd=0, cursor="hand2")
        self.t.set(q, "إغلاق البرنامج", 9, OFF, BG, underline=True)
        q.pack(side="left")
        q.bind("<Button-1>", lambda e: self.app.quit())

        w.update_idletasks()
        sw, sh = w.winfo_screenwidth(), w.winfo_screenheight()
        w.geometry(f"+{(sw - w.winfo_width()) // 2}+{max(0, (sh - w.winfo_height()) // 3)}")
        self._exclude_from_capture()

    def _exclude_from_capture(self):
        # اللوحة ما تنقرأ بالـOCR (عشان ما يترجم البرنامج نفسه)
        if getattr(self.app, "debug_visible", False):
            return
        try:
            u = ctypes.windll.user32
            u.GetParent.restype = ctypes.c_void_p
            u.GetParent.argtypes = [ctypes.c_void_p]
            hwnd = u.GetParent(self.win.winfo_id()) or self.win.winfo_id()
            u.SetWindowDisplayAffinity(ctypes.c_void_p(hwnd), 0x11)
        except Exception:
            pass

    def _do(self, fn):
        # نخفي اللوحة أول عشان ما تغطي النص اللي نبي نترجمه
        def run():
            self.hide()
            self.app.root.after(120, fn)
        return run

    def _section(self, title):
        f = tk.Frame(self.win, bg=BG)
        f.pack(fill="x", padx=22, pady=(12, 4))
        self.t.label(f, title, 10, ACCENT, BG, True).pack(side="right")
        tk.Frame(f, bg=LINE, height=1).pack(side="right", fill="x", expand=True, padx=(0, 10), pady=(3, 0))

    def _card(self):
        card = tk.Frame(self.win, bg=CARD, highlightthickness=1, highlightbackground=LINE)
        card.pack(fill="x", padx=22, pady=3)
        inner = tk.Frame(card, bg=CARD)
        inner.pack(fill="x", padx=14, pady=9)
        return inner

    def _row(self, key, title, desc, hotkey, command):
        inner = self._card()
        text = tk.Frame(inner, bg=CARD)
        text.pack(side="right", fill="x", expand=True)
        top = tk.Frame(text, bg=CARD)
        top.pack(anchor="e")
        self.t.label(top, title, 12, FG, CARD, True).pack(side="right")
        if hotkey:
            tk.Label(top, text=hotkey, font=("Consolas", 9), fg=MUTED, bg=CARD_HI, padx=6
                     ).pack(side="right", padx=(0, 8))
        desc_lbl = self.t.label(text, desc, 9, MUTED, CARD)
        desc_lbl.pack(anchor="e", pady=(2, 0))
        sw = Switch(inner, command)
        sw.pack(side="left")
        state = tk.Label(inner, bg=CARD, bd=0, width=64, anchor="center")
        state.pack(side="left", padx=(8, 0))
        self.rows[key] = (sw, state, desc_lbl)

    def _slider(self, key, title, lo, hi, unit):
        inner = self._card()
        self.t.label(inner, title, 12, FG, CARD, True).pack(side="right")
        val = tk.Label(inner, text="", font=(FONT, 10, "bold"), fg=ACCENT, bg=CARD, width=5)
        val.pack(side="left")

        def changed(v, final):
            val.configure(text=f"{v}{unit}")
            self.app.set_option(key, v, save=final)

        sc = Slider(inner, lo, hi, changed)
        sc.pack(side="left", padx=(6, 12))
        self.rows[key] = (sc, val, unit)

    def _button(self, parent, text, cmd, bg=CARD_HI, fg=FG):
        hover = "#7db6fb" if bg == ACCENT else "#262b3d"
        # Tk يتجاهل الحشو حول الصور، فنحط الصورة داخل إطار بحشو
        box = tk.Frame(parent, bg=bg, cursor="hand2", highlightthickness=1,
                       highlightbackground=bg if bg == ACCENT else LINE)
        box.pack(side="right", padx=(8, 0))
        b = tk.Label(box, bg=bg, bd=0, cursor="hand2")
        self.t.set(b, text, 10, fg, bg, True)
        b.pack(padx=16, pady=9)

        def paint(c):
            box.configure(bg=c)
            b.configure(bg=c)
            self.t.set(b, text, 10, fg, c, True)
        for wdg in (box, b):
            wdg.bind("<Button-1>", lambda e: cmd())
            wdg.bind("<Enter>", lambda e: paint(hover))
            wdg.bind("<Leave>", lambda e: paint(bg))

    # ---------- تحديث الحالة ----------
    def refresh(self):
        if self.win is None:
            return
        st = self.app.panel_state()
        for key, (w, label, unit) in self.rows.items():
            if isinstance(w, Switch):
                if st.get(key + "_desc"):          # وصف حيّ (مثلًا: لازم تسجّل دخول)
                    self.t.set(unit, st[key + "_desc"], 9, MUTED, CARD)
                enabled = st.get(key + "_enabled", True)
                w.set(st.get(key), enabled)
                if not enabled:
                    self.t.set(label, "غير متاح", 10, DISABLED, CARD, True)
                elif st.get(key):
                    self.t.set(label, "مفعّل", 10, ON, CARD, True)
                else:
                    self.t.set(label, "متوقف", 10, OFF, CARD, True)
            else:
                w.set(st.get(key))
                label.configure(text=f"{st.get(key)}{unit}")
        running = st.get("sub") or st.get("live")
        bg = ON_DIM if running else CARD
        self.status.configure(bg=bg)
        self.status_box.configure(bg=bg)
        self.t.set(self.status, "● يعمل" if running else "● جاهز", 10, ON if running else MUTED, bg, True)
