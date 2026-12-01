# -*- coding: utf-8 -*-
"""
مترجم الشاشة الفوري — English → العربية
يلتقط النص الإنجليزي من الشاشة (Windows OCR) ويعرض ترجمته فوقه في نفس المكان.

الاختصارات:
  Ctrl+Alt+T   ترجمة الشاشة كاملة (اضغط مرة ثانية للإخفاء)
  Ctrl+Alt+R   حدد منطقة بالماوس وترجمها
  Ctrl+Alt+L   الوضع المباشر: يتابع المنطقة/الشاشة ويحدّث الترجمة تلقائيًا
  Ctrl+Alt+S   ترجمة الأفلام والفيديو   (Ctrl+Shift+Alt+S لتحديد مكانها)
  Ctrl+Alt+O   لوحة الخيارات
  Esc          إخفاء الترجمة (يعمل فقط والترجمة ظاهرة)
  Ctrl+Alt+Q   إغلاق البرنامج
"""
import asyncio
import ctypes
import ctypes.wintypes as wt
import hashlib
import json
import os
import queue
import re
import sys
import threading
import time
import tkinter as tk

# خيوط المترجم المحلي (OpenMP) افتراضيًا تظل "تلف" على المعالج وهي تنتظر الشغل الجاي.
# PASSIVE = تنام لين يجيها شغل: يوفر ~10% من نواة وقت اللعب، والترجمة أبطأ بـ20ms بس.
os.environ.setdefault("OMP_WAIT_POLICY", "PASSIVE")
os.environ.setdefault("KMP_BLOCKTIME", "0")

# ---------- DPI: نشتغل على البكسل الحقيقي ----------
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    try:
        ctypes.windll.user32.SetProcessDPIAware()
    except Exception:
        pass

import mss
grabber = getattr(mss, "MSS", None) or mss.mss
import urllib.parse
import urllib.request
from PIL import Image
from overlay import LayeredWindow, Renderer, Style
from panel import Panel
from winrt.windows.globalization import Language
from winrt.windows.graphics.imaging import BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap
from winrt.windows.media.ocr import OcrEngine
from winrt.windows.storage.streams import DataWriter

APP_DIR = os.path.dirname(os.path.abspath(__file__))
CONFIG_FILE = os.path.join(APP_DIR, "config.json")
OLLAMA = "http://localhost:11434"
# النماذج المحلية بالترتيب: الأسرع أولًا (تُستخدم فقط إذا اخترت "ollama" في config.json)
AI_MODELS = ["qwen2.5:7b", "qwen2.5:14b", "qwen3", "gemma3", "llama3.1"]
DEFAULT_CONFIG = {
    "_help": "ai_engine: auto = اشتراكك عبر Claude Code إذا مثبت | claude_code | claude (مفتاح API) | ollama (يستهلك كرت الشاشة) | off",
    "ai_engine": "auto",
    "claude_code_model": "haiku",
    "google": True,
    "ai": True,
    "glass": True,
    "dim": 35,
    "font_scale": 100,
    "show_panel": True,
    "claude_model": "claude-opus-5-5",
    "anthropic_api_key": "",
}


def load_config():
    try:
        with open(CONFIG_FILE, encoding="utf-8-sig") as f:
            cfg = {**DEFAULT_CONFIG, **json.load(f)}
    except Exception:
        cfg = dict(DEFAULT_CONFIG)
        if os.path.exists(CONFIG_FILE):
            return cfg          # الملف موجود بس فيه خطأ: ما نكتب فوقه (ما نضيّع مفتاحك وإعداداتك)
        try:
            with open(CONFIG_FILE, "w", encoding="utf-8") as f:
                json.dump(cfg, f, ensure_ascii=False, indent=2)
        except Exception:
            pass
    return cfg


_cfg_lock = threading.Lock()


def save_config(updates):
    with _cfg_lock:
        cfg = load_config()
        cfg.update(updates)
        try:
            tmp = CONFIG_FILE + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(cfg, f, ensure_ascii=False, indent=2)
            os.replace(tmp, CONFIG_FILE)
        except Exception:
            pass


DEBUG_VISIBLE = "--visible" in sys.argv  # يخلي الطبقة تظهر في لقطات الشاشة (للتجربة)

# ---------- التوقيت ----------
LIVE_INTERVAL = 1.2      # ثواني بين كل تحديث في الوضع المباشر

user32 = ctypes.windll.user32
user32.GetParent.restype = wt.HWND
user32.GetWindowLongPtrW.restype = ctypes.c_ssize_t
user32.GetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int]
user32.SetWindowLongPtrW.restype = ctypes.c_ssize_t
user32.SetWindowLongPtrW.argtypes = [wt.HWND, ctypes.c_int, ctypes.c_ssize_t]

GWL_EXSTYLE = -20
WS_EX_LAYERED = 0x80000
WS_EX_TRANSPARENT = 0x20
WS_EX_TOOLWINDOW = 0x80
WS_EX_NOACTIVATE = 0x8000000
WDA_EXCLUDEFROMCAPTURE = 0x11
MOD_ALT, MOD_CONTROL, MOD_NOREPEAT = 0x1, 0x2, 0x4000
WM_HOTKEY, WM_USER = 0x312, 0x400
VK_ESCAPE = 0x1B

HK_FULL, HK_REGION, HK_LIVE, HK_QUIT, HK_ESC, HK_SUB, HK_SUB_AREA, HK_PANEL = 1, 2, 3, 4, 5, 6, 7, 8
MOD_SHIFT = 0x4
SUB_INTERVAL = 0.18  # ثواني بين كل فحص للترجمة النصية (الفحص رخيص؛ الـOCR فقط لما تتغير الترجمة)
SUB_FORCE_OCR = 0.7  # نقرأ إجباريًا كل هالمدة حتى لو ما تغيّر شي
SUB_MIN_GAP = 0.45   # أقل وقت بين قراءتين (يحمي المعالج لما المشهد يتحرك كثير باللعبة)
SUB_FULL_EVERY = 2.0 # قراءة كاملة للمنطقة كل هالمدة لو ما لقينا شكل ترجمة (احتياط)
OCR_TARGET = 1800    # أقل بعد للصورة قبل ما نكبّرها للقراءة
GOOGLE_WAIT = 0.6    # أقصى انتظار لـGoogle قبل ما نعرض الترجمة المحلية (تتحدث لحالها لما يوصل)
MEM_CACHE_MAX = 4000  # ترجمات الجلسة الحالية فقط (بالذاكرة، ما تنحفظ على القرص)
ARGOS_DIR = os.path.join(os.path.expanduser("~"), ".local", "share", "argos-translate", "packages", "en_ar")
SENT_SPLIT = re.compile(r"(?<=[.!?])\s+(?=[A-Z\"'“(])")

# تعليمات الأزرار بالألعاب: Press/Hold/Tap <زر> to <فعل>
PROMPT_RE = re.compile(r"^(press|hold|tap|click|use)\s+(\[?[\w+\-]{1,12}\]?|any key|any button|left click|right click)\s+to\s+(.{2,80})$", re.I)
PROMPT_VERBS = {"press": "اضغط", "hold": "اضغط مطولًا على", "tap": "انقر", "click": "انقر",
                "use": "استخدم"}
KEY_NAMES = {"any key": "أي زر", "any button": "أي زر", "left click": "الزر الأيسر",
             "right click": "الزر الأيمن"}
PURPOSE = {
    "continue": "للمتابعة", "skip": "للتخطي", "interact": "للتفاعل", "start": "للبدء",
    "confirm": "للتأكيد", "cancel": "للإلغاء", "exit": "للخروج", "quit": "للخروج",
    "pause": "للإيقاف المؤقت", "reload": "لإعادة التعبئة", "jump": "للقفز", "sprint": "للركض",
    "run": "للركض", "select": "للاختيار", "go back": "للرجوع", "return": "للرجوع", "back": "للرجوع",
    "retry": "لإعادة المحاولة", "open": "للفتح", "close": "للإغلاق", "pick up": "للالتقاط",
    "talk": "للتحدث", "use": "للاستخدام", "equip": "للتجهيز", "buy": "للشراء", "sell": "للبيع",
    "save": "للحفظ", "load": "للتحميل", "aim": "للتصويب", "shoot": "لإطلاق النار",
    "fire": "لإطلاق النار", "crouch": "للانحناء", "climb": "للتسلق", "search": "للبحث",
    "drive": "للقيادة", "enter": "للدخول", "enter vehicle": "لركوب المركبة", "exit vehicle": "للنزول من المركبة",
    "loot": "لجمع الغنائم", "inspect": "للفحص", "examine": "للفحص", "read": "للقراءة",
    "play": "للعب", "resume": "للاستئناف", "restart": "لإعادة البدء", "respawn": "للعودة للحياة",
    "open map": "لفتح الخريطة", "open inventory": "لفتح الحقيبة", "open the door": "لفتح الباب",
}

# مصطلحات القوائم الشائعة (تُطبّق على أزرار وقوائم الألعاب فقط، مو على حوار الأفلام)
UI_TERMS = {
    "settings": "الإعدادات", "options": "الخيارات", "continue": "متابعة", "new game": "لعبة جديدة",
    "load game": "تحميل لعبة", "save game": "حفظ اللعبة", "load": "تحميل", "save": "حفظ",
    "quit": "خروج", "exit": "خروج", "quit game": "الخروج من اللعبة", "exit game": "الخروج من اللعبة",
    "resume": "استئناف", "pause": "إيقاف مؤقت", "paused": "متوقف مؤقتًا", "back": "رجوع",
    "cancel": "إلغاء", "confirm": "تأكيد", "apply": "تطبيق", "accept": "قبول", "decline": "رفض",
    "yes": "نعم", "no": "لا", "ok": "موافق", "close": "إغلاق", "next": "التالي", "previous": "السابق",
    "skip": "تخطي", "start": "ابدأ", "play": "العب", "retry": "إعادة المحاولة",
    "retry checkpoint": "إعادة المحاولة من نقطة الحفظ", "restart": "إعادة البدء",
    "restart mission": "إعادة بدء المهمة", "main menu": "القائمة الرئيسية", "menu": "القائمة",
    "inventory": "الحقيبة", "map": "الخريطة", "quests": "المهام", "quest": "مهمة", "missions": "المهام",
    "mission": "مهمة", "objective": "الهدف", "objectives": "الأهداف", "new objective": "هدف جديد",
    "mission complete": "اكتملت المهمة", "mission failed": "فشلت المهمة", "mission passed": "نجحت المهمة",
    "quest complete": "اكتملت المهمة", "game over": "انتهت اللعبة", "you died": "لقد متّ",
    "level up": "ارتفع المستوى", "level": "المستوى", "health": "الصحة", "armor": "الدرع",
    "stamina": "القدرة على التحمل", "ammo": "الذخيرة", "weapons": "الأسلحة", "weapon": "سلاح",
    "skills": "المهارات", "skill tree": "شجرة المهارات", "abilities": "القدرات", "equipment": "العتاد",
    "equip": "تجهيز", "unequip": "إزالة التجهيز", "upgrade": "ترقية", "upgrades": "الترقيات",
    "craft": "صناعة", "crafting": "الصناعة", "loot": "غنائم", "shop": "المتجر", "store": "المتجر",
    "buy": "شراء", "sell": "بيع", "difficulty": "مستوى الصعوبة", "easy": "سهل", "normal": "عادي",
    "hard": "صعب", "graphics": "الرسومات", "display": "العرض", "audio": "الصوت", "sound": "الصوت",
    "controls": "التحكم", "controller": "يد التحكم", "keyboard": "لوحة المفاتيح", "gameplay": "أسلوب اللعب",
    "language": "اللغة", "subtitles": "الترجمة النصية", "brightness": "السطوع", "resolution": "الدقة",
    "fullscreen": "ملء الشاشة", "windowed": "نافذة", "volume": "مستوى الصوت", "music": "الموسيقى",
    "master volume": "مستوى الصوت العام", "sensitivity": "الحساسية", "invert y-axis": "عكس المحور الرأسي",
    "loading": "جارٍ التحميل", "loading...": "جارٍ التحميل…", "saving": "جارٍ الحفظ",
    "press any key": "اضغط أي زر", "press any key to continue": "اضغط أي زر للمتابعة",
    "press start": "اضغط ابدأ", "hold to skip": "اضغط مطولًا للتخطي", "interact": "تفاعل",
    "pick up": "التقاط", "open": "فتح", "talk": "تحدث", "use": "استخدام", "reload": "إعادة التعبئة",
    "sprint": "ركض", "jump": "قفز", "crouch": "انحناء", "attack": "هجوم", "aim": "تصويب",
    "achievements": "الإنجازات", "achievement unlocked": "تم فتح إنجاز", "credits": "شارة النهاية",
    "chapter": "الفصل", "checkpoint": "نقطة الحفظ", "autosave": "حفظ تلقائي", "multiplayer": "متعدد اللاعبين",
    "single player": "لاعب واحد", "online": "عبر الإنترنت", "offline": "بدون إنترنت", "friends": "الأصدقاء",
    "profile": "الملف الشخصي", "help": "مساعدة", "search": "بحث", "home": "الرئيسية", "library": "المكتبة",
    "downloads": "التنزيلات", "install": "تثبيت", "update": "تحديث", "sign in": "تسجيل الدخول",
    "sign out": "تسجيل الخروج", "log in": "تسجيل الدخول", "log out": "تسجيل الخروج",
}
ENGLISH = re.compile(r"[A-Za-z]{2,}")
ARABIC = re.compile(r"[؀-ۿ]")


# =====================================================================
#  OCR
# =====================================================================
class Ocr:
    def __init__(self):
        self.engine = OcrEngine.try_create_from_language(Language("en-US"))
        if self.engine is None:
            raise RuntimeError("Windows OCR (English) غير متوفر")

    _tls = threading.local()

    async def _recognize(self, bgra: bytes, w: int, h: int):
        writer = DataWriter()
        writer.write_bytes(bgra)
        buf = writer.detach_buffer()
        # IGNORE: قناة الشفافية من mss مالها معنى، فما نحتاج نحوّل الصورة
        bmp = SoftwareBitmap.create_copy_from_buffer(
            buf, BitmapPixelFormat.BGRA8, w, h, BitmapAlphaMode.IGNORE)
        return await self.engine.recognize_async(bmp)

    def _loop(self):
        loop = getattr(self._tls, "loop", None)
        if loop is None:
            loop = self._tls.loop = asyncio.new_event_loop()
        return loop

    def read(self, shot, scale=None):
        """يرجع أسطر بإحداثيات الشاشة."""
        w, h = shot.size
        # الشاشات الكبيرة تنقرأ بحجمها الطبيعي (أسرع ×3)، والمناطق الصغيرة نكبّرها للدقة
        if scale is None:
            scale = 1.0 if max(w, h) >= OCR_TARGET else min(2.0, OCR_TARGET / max(w, h))
        scale = min(scale, OcrEngine.max_image_dimension / max(w, h))
        data, sw, sh = bytes(shot.raw), w, h
        if scale != 1.0:
            from PIL import Image
            # نعامل BGRA كـRGBA: التكبير ما يهمه ترتيب القنوات، فنوفر التحويل
            img = Image.frombuffer("RGBA", (w, h), bytes(shot.raw), "raw", "RGBA", 0, 1)
            sw, sh = int(w * scale), int(h * scale)
            data = img.resize((sw, sh), Image.BILINEAR).tobytes()
        result = self._loop().run_until_complete(self._recognize(data, sw, sh))

        lines = []
        for line in result.lines:
            words = []
            for wd in line.words:
                rc = wd.bounding_rect
                words.append((wd.text, rc.x / scale + shot.left, rc.y / scale + shot.top,
                              rc.width / scale, rc.height / scale))
            # نقسم السطر إذا فيه فراغ كبير (أعمدة مختلفة)
            seg = []
            for wd in words:
                if seg:
                    prev = seg[-1]
                    gap = wd[1] - (prev[1] + prev[3])
                    hgt = max(prev[4], wd[4])
                    if gap > hgt * 3.6:
                        lines.append(_mk_line(seg))
                        seg = []
                seg.append(wd)
            if seg:
                lines.append(_mk_line(seg))
        return lines


def _mk_line(words):
    x0 = min(w[1] for w in words)
    y0 = min(w[2] for w in words)
    x1 = max(w[1] + w[3] for w in words)
    y1 = max(w[2] + w[4] for w in words)
    return {"text": " ".join(w[0] for w in words), "x0": x0, "y0": y0, "x1": x1, "y1": y1,
            "lh": y1 - y0}


def merge_rows(lines, gap_factor):
    """يجمع القطع اللي على نفس السطر (الـOCR أحيانًا يقسم السطر الواحد لكلمات منفصلة)."""
    lines = sorted(lines, key=lambda l: ((l["y0"] + l["y1"]) / 2, l["x0"]))
    rows = []
    for ln in lines:
        target = None
        for r in reversed(rows[-8:]):
            ov = min(r["y1"], ln["y1"]) - max(r["y0"], ln["y0"])
            if ov >= 0.5 * min(r["lh"], ln["lh"]):
                gap = max(ln["x0"] - r["x1"], r["x0"] - ln["x1"])
                if gap <= gap_factor * max(r["lh"], ln["lh"]):
                    target = r
                    break
        if target is None:
            rows.append({**ln, "parts": [ln]})
        else:
            target["parts"].append(ln)
            target["x0"] = min(target["x0"], ln["x0"]); target["x1"] = max(target["x1"], ln["x1"])
            target["y0"] = min(target["y0"], ln["y0"]); target["y1"] = max(target["y1"], ln["y1"])
    for r in rows:
        parts = sorted(r.pop("parts"), key=lambda p: p["x0"])
        r["text"] = " ".join(p["text"] for p in parts)
        r["lh"] = max(p["lh"] for p in parts)
    return rows


SENT_END = ".!?:;>»\"”)"


def group_blocks(lines):
    """يجمع الأسطر لجمل/فقرات كاملة عشان تترجم بمعناها مو كلمة كلمة."""
    lines = sorted(merge_rows(lines, 3.6), key=lambda l: (l["y0"], l["x0"]))
    blocks = []
    for ln in lines:
        placed = False
        for b in reversed(blocks[-8:]):
            last = b["lines"][-1]
            gap = ln["y0"] - last["y1"]
            if not (-3 <= gap < last["lh"] * 1.0):
                continue
            if not (0.72 < ln["lh"] / max(1, last["lh"]) < 1.38):
                continue
            overlap = min(ln["x1"], b["x1"]) - max(ln["x0"], b["x0"])
            if overlap <= 0:
                continue
            left_aligned = abs(ln["x0"] - b["x0"]) < last["lh"] * 1.5
            centered = abs((ln["x0"] + ln["x1"]) / 2 - (b["x0"] + b["x1"]) / 2) < last["lh"] * 2
            if not (left_aligned or centered):
                continue
            prev = last["text"].rstrip()
            nxt = ln["text"].lstrip()
            ends = prev[-1:] in SENT_END
            continues = nxt[:1].islower() or nxt[:1] in ",;-–(" or prev[-1:] in ",-–"
            long_prev = len(prev.split()) >= 4
            # كمّل الجملة: السطر الجاي يبدأ بحرف صغير، أو السطر السابق طويل وما انتهى بنقطة
            if continues or (long_prev and not ends) or (long_prev and ends and len(nxt.split()) >= 4):
                b["lines"].append(ln)
                b["x0"] = min(b["x0"], ln["x0"]); b["x1"] = max(b["x1"], ln["x1"])
                b["y1"] = max(b["y1"], ln["y1"])
                placed = True
                break
        if not placed:
            blocks.append({"lines": [ln], "x0": ln["x0"], "y0": ln["y0"],
                           "x1": ln["x1"], "y1": ln["y1"]})
    out = []
    for b in blocks:
        text = re.sub(r"\s+", " ", " ".join(l["text"] for l in b["lines"])).strip()
        if not ENGLISH.search(text) or len(ARABIC.findall(text)) > len(text) / 3:
            continue
        b["text"] = text
        b["lh"] = sum(l["lh"] for l in b["lines"]) / len(b["lines"])
        out.append(b)
    return out


def subtitle_blocks(lines, area_h):
    """الترجمة النصية: كل اللي على نفس السطر + الأسطر المتقاربة = جملة وحدة."""
    lines = [l for l in lines if l["lh"] >= area_h * 0.02]
    lines = [l for l in merge_rows(lines, 6.0) if ENGLISH.search(l["text"])]
    lines.sort(key=lambda l: l["y0"])
    blocks = []
    for ln in lines:
        cx = (ln["x0"] + ln["x1"]) / 2
        if blocks:
            b = blocks[-1]
            bcx = (b["x0"] + b["x1"]) / 2
            if ln["y0"] - b["y1"] < ln["lh"] * 1.2 and abs(cx - bcx) < (b["x1"] - b["x0"]) * 0.6 + ln["lh"] * 3:
                b["lines"].append(ln)
                b["x0"] = min(b["x0"], ln["x0"]); b["x1"] = max(b["x1"], ln["x1"])
                b["y1"] = max(b["y1"], ln["y1"])
                continue
        blocks.append({"lines": [ln], "x0": ln["x0"], "y0": ln["y0"], "x1": ln["x1"], "y1": ln["y1"]})
    for b in blocks:
        b["text"] = re.sub(r"\s+", " ", " ".join(l["text"] for l in b["lines"])).strip()
        b["lh"] = sum(l["lh"] for l in b["lines"]) / len(b["lines"])
        b["sub"] = True
    return blocks


def text_mask(shot):
    """خريطة مصغّرة للبكسلات الفاتحة (أبيض/أصفر) — تكلف ~2ms بدل OCR كامل."""
    import numpy as np
    w, h = shot.size
    a = np.frombuffer(shot.raw, np.uint8).reshape(h, w, 4)[::3, ::3]
    return a[..., :3].max(axis=2) > 165     # أي لون فاتح: أبيض/أصفر/سماوي/أخضر/رمادي


def text_bbox(shot):
    """يلقى مكان الترجمة داخل المنطقة: حروف فاتحة جنبها حد غامق (شكل الترجمة باللعب والأفلام).
    يرجع (x0, y0, x1, y1) بإحداثيات اللقطة أو None. تكلفة ~3ms."""
    import numpy as np
    w, h = shot.size
    a = np.frombuffer(shot.raw, np.uint8).reshape(h, w, 4)[::2, ::2, :3]
    mx = a.max(axis=2)
    bright, dark = mx > 170, mx < 90
    near = np.zeros_like(dark)
    near[:, 2:] |= dark[:, :-2]; near[:, :-2] |= dark[:, 2:]
    near[2:, :] |= dark[:-2, :]; near[:-2, :] |= dark[2:, :]
    hit = bright & near
    rows = np.where(hit.sum(axis=1) >= 3)[0]
    if rows.size == 0:
        return None
    cols = np.where(hit[rows].any(axis=0))[0]
    m = 22
    x0, x1 = int(cols.min()) * 2 - m, int(cols.max()) * 2 + 2 + m
    y0, y1 = int(rows.min()) * 2 - m, int(rows.max()) * 2 + 2 + m
    return max(0, x0), max(0, y0), min(w, x1), min(h, y1)


def crop_shot(shot, box):
    import types
    import numpy as np
    w, h = shot.size
    x0, y0, x1, y1 = box
    arr = np.frombuffer(shot.raw, np.uint8).reshape(h, w, 4)[y0:y1, x0:x1]
    raw = bytearray(arr.tobytes())
    return types.SimpleNamespace(raw=raw, bgra=bytes(raw), size=(x1 - x0, y1 - y0),
                                 left=shot.left + x0, top=shot.top + y0)


def read_subtitle(ocr, shot, full=False):
    """قراءة الترجمة بدقة: نقص مكان النص ونكبّره ×2 (الترجمة باللعب غالبًا صغيرة ورفيعة)."""
    box = None if full else text_bbox(shot)
    if box is None:
        return ocr.read(shot, scale=1.5) if full else []
    x0, y0, x1, y1 = box
    sub = crop_shot(shot, box)
    # تكبير ×2 للنص الصغير، بس نحد حجم الصورة عشان المعالج (القراءة تاخذ وقت حسب الحجم)
    px = (x1 - x0) * (y1 - y0)
    scale = 2.0 if px * 4 <= 1_600_000 else (1.5 if px * 2.25 <= 2_600_000 else 1.0)
    return ocr.read(sub, scale=scale)


_WORD = re.compile(r"^[\"'“‘(\[—–-]*([A-Za-z]+(?:['’-][A-Za-z]+)*)[.,!?;:\"'”’)\]…—–-]*$")


def _good_token(t):
    m = _WORD.match(t)
    if not m:
        return t.isdigit()
    w = m.group(1).replace("'", "").replace("’", "").replace("-", "")
    # كلمة سليمة: كلها صغيرة، أو أول حرف كبير، أو كلها كبيرة (مو "bUmps" أو "nighYout")
    return w.islower() or w.isupper() or (w[:1].isupper() and w[1:].islower())


def ocr_score(text):
    """عدد حروف الكلمات السليمة: كل ما زاد = القراءة أنظف وأكمل."""
    return sum(len(t) for t in text.split() if _good_token(t))


def ocr_quality(text):
    """نسبة الكلمات السليمة في القراءة (0..1)."""
    total = sum(len(t) for t in text.split())
    return ocr_score(text) / total if total else 0.0


def mask_changed(a, b):
    import numpy as np
    if a.shape != b.shape:
        return True
    diff = np.count_nonzero(a ^ b)
    return diff > max(6, 0.04 * max(np.count_nonzero(a), np.count_nonzero(b)))


def np_absdiff(a, b):
    import numpy as np
    return float(np.abs(a - b).mean()) if a.shape == b.shape else 255.0


def similar(a, b):
    import difflib
    return difflib.SequenceMatcher(None, a, b).ratio()


# =====================================================================
#  الترجمة (مع كاش)
# =====================================================================
class Translator:
    """Google للترجمة الفورية + ذكاء اصطناعي محلي (Ollama) يحسّنها بالخلفية + قاموس شخصي."""

    AI_PROMPT = (
        "You translate English screen text (apps, games, menus, titles, subtitles, chat) into natural, "
        "fluent Arabic. Translate the MEANING, never word-by-word. Titles and short phrases must read like "
        "a real Arabic title (e.g. 'Island Dreams' -> 'جزيرة الأحلام', 'Retry Checkpoint' -> "
        "'إعادة المحاولة من نقطة الحفظ'). Use the standard Arabic terms for menus and buttons. "
        "Keep numbers, brand names, file names, keyboard keys and code as they are. "
        "OCR may add small typos: infer the intended words. "
        "All texts come from the same screen, use them as context for each other. "
        'Reply ONLY with JSON: {"ar": [ ... ]} with exactly the same count and order as the input.')

    def __init__(self, on_improved=None, on_ai_status=None):
        self.on_improved = on_improved
        self.on_ai_status = on_ai_status
        # كل الترجمة من النص الظاهر بالشاشة الحين؛ ما فيه ترجمات محفوظة من قبل
        self.cache = {}
        self.ai_cache = {}
        self.ai_enabled = True
        self.ai_model = None
        self.ai_queue = queue.Queue()
        self.ai_pending = set()
        from concurrent.futures import ThreadPoolExecutor
        self.pool = ThreadPoolExecutor(4)      # خيوط ثابتة = اتصالات مفتوحة دائمًا
        self.off_cache = {}
        self.off_lock = threading.Lock()
        self.offline = None
        self.g_pending = set()
        self.use_google = bool(load_config().get("google", True))
        threading.Thread(target=self._load_offline, daemon=True).start()
        threading.Thread(target=self._ai_loop, daemon=True).start()

    @staticmethod
    def _norm(text):
        text = re.sub(r"\s+", " ", text)
        return re.sub(r"[\s.!?:;,…]+$", "", text).strip().lower()

    def trim(self):
        for d in (self.cache, self.ai_cache, self.off_cache):
            if len(d) > MEM_CACHE_MAX:
                for k in list(d)[:len(d) - MEM_CACHE_MAX // 2]:
                    d.pop(k, None)

    # ---------- أفضل ترجمة متوفرة: مصطلحات القوائم > الذكاء الاصطناعي > Google > المحلي ----------
    def fixed(self, text, ui=True):
        k = self._norm(text)
        return UI_TERMS.get(k) if ui else None

    def best(self, text, ui=True):
        return (self.fixed(text, ui) or self.ai_cache.get(text) or self.cache.get(text)
                or self.off_cache.get(text))

    # ---------- Google (اتصال مفتوح + قاطع عند الحظر) ----------
    _local = threading.local()
    google_block_until = 0.0

    def _google(self, text):
        import http.client
        if time.time() < self.google_block_until:
            return None
        body = urllib.parse.urlencode({"q": text})
        path = "/translate_a/single?client=gtx&sl=en&tl=ar&dt=t"
        headers = {"User-Agent": "Mozilla/5.0",
                   "Content-Type": "application/x-www-form-urlencoded;charset=utf-8"}
        for attempt in range(2):
            conn = getattr(self._local, "conn", None)
            if conn is None:
                conn = http.client.HTTPSConnection("translate.googleapis.com", timeout=2.5)
                self._local.conn = conn
            try:
                conn.request("POST", path, body=body, headers=headers)
                resp = conn.getresponse()
                raw = resp.read()
                if resp.status != 200:
                    # Google حدّ الطلبات: نوقفه 5 دقايق ونعتمد على الأوفلاين
                    Translator.google_block_until = time.time() + 300
                    self._local.conn = None
                    return None
                data = json.loads(raw)
                return "".join(seg[0] for seg in data[0] if seg and seg[0])
            except Exception:
                try:
                    conn.close()
                except Exception:
                    pass
                self._local.conn = None
        Translator.google_block_until = time.time() + 60
        return None

    # ---------- ترجمة محلية على المعالج (نموذج Argos مباشرة عبر CTranslate2) ----------
    # بدون torch/stanza: تحميل 0.2 ثانية بدل 5، وكل جملة 30-90ms على خيطين فقط، وبدون كرت الشاشة
    def _load_offline(self):
        try:
            import ctranslate2
            import sentencepiece
            model = os.path.join(ARGOS_DIR, "model")
            tr = ctranslate2.Translator(model, device="cpu", compute_type="int8",
                                        inter_threads=1, intra_threads=2)
            sp = sentencepiece.SentencePieceProcessor(
                model_file=os.path.join(ARGOS_DIR, "sentencepiece.model"))
            self.offline = (tr, sp)
            self._offline_batch(["Hello there."])       # تسخين
        except Exception:
            self.offline = None

    def _offline_batch(self, texts):
        """يترجم مجموعة نصوص بطلب واحد. يرجع dict: النص -> الترجمة."""
        if self.offline is None or not texts:
            return {}
        # تعليمات الألعاب "Press F to ..." النموذج المحلي يغلط فيها (Press = صحافة): نركّبها بأنفسنا
        done, rest, purposes = {}, [], {}
        for t in texts:
            m = PROMPT_RE.match(t.strip())
            if m:
                verb, key, what = m.group(1).lower(), m.group(2), m.group(3).strip(" .!")
                key = KEY_NAMES.get(key.lower(), key)
                p = PURPOSE.get(what.lower())
                if p:
                    done[t] = f"{PROMPT_VERBS[verb]} {key} {p}"
                else:
                    purposes[t] = (PROMPT_VERBS[verb], key, "to " + what)
            else:
                rest.append(t)
        if purposes:
            got = self._offline_raw([v[2] for v in purposes.values()])
            for t, (verb, key, src) in purposes.items():
                p = got.get(src, "")
                if p and not p.startswith("ل"):
                    p = "من أجل " + p
                done[t] = f"{verb} {key} {p}".strip()
        done.update(self._offline_raw(rest))
        return done

    def _offline_raw(self, texts):
        if not texts:
            return {}
        tr, sp = self.offline
        pieces, owner = [], []
        for i, t in enumerate(texts):
            for s in SENT_SPLIT.split(t):          # النموذج مدرّب على جمل مفردة
                if s.strip():
                    pieces.append(s.strip()); owner.append(i)
        try:
            with self.off_lock:
                res = tr.translate_batch([sp.encode(p, out_type=str) for p in pieces],
                                         beam_size=2, max_decoding_length=200,
                                         max_batch_size=32)
        except Exception:
            return {}
        out = [[] for _ in texts]
        for i, r in zip(owner, res):
            out[i].append(sp.decode(r.hypotheses[0]).strip())
        return {t: " ".join(o) for t, o in zip(texts, out) if any(o)}

    def _known(self, t, ui=True):
        return self.fixed(t, ui) or self.ai_cache.get(t) or self.cache.get(t)

    def _google_many(self, texts):
        """عدة نصوص بطلب واحد (سطر لكل نص) = طلبات أقل وما ينحظر الـIP."""
        if len(texts) == 1:
            r = self._google(texts[0])
            return [r] if r else None
        r = self._google("\n".join(t.replace("\n", " ") for t in texts))
        if not r:
            return None
        parts = [p.strip() for p in r.split("\n")]
        if len(parts) == len(texts) and all(parts):   # سطر فاضي = Google دمج سطرين
            return parts
        # الأسطر اختلطت: نترجم كل نص لحاله بدل ما نخاطر بترجمات بمكان غلط (نادر)
        out = [self._google(t) for t in texts]
        return out if all(out) else None

    @staticmethod
    def _chunks(texts, n=8, chars=1200):
        cur, size = [], 0
        for t in texts:
            if cur and (len(cur) >= n or size + len(t) > chars):
                yield cur; cur, size = [], 0
            cur.append(t); size += len(t)
        if cur:
            yield cur

    def _store_google(self, batch, fut):
        for s in batch:
            self.g_pending.discard(s)
        try:
            res = fut.result()
        except Exception:
            res = None
        if res:
            for s, d in zip(batch, res):
                if d and ARABIC.search(d):
                    self.cache[s] = d
        return bool(res)

    def _google_done(self, batch, fut):
        """نتيجة Google وصلت بعد ما عرضنا المحلية: نحدّث الشاشة."""
        if self._store_google(batch, fut) and self.on_improved:
            self.on_improved()

    def translate(self, texts, wait=GOOGLE_WAIT, ui=True):
        """يرجع ترجمة فورية دائمًا تقريبًا: المحلي جاهز خلال ~0.1 ثانية،
        وGoogle يتسابق معه؛ إذا تأخر عن المهلة تنعرض المحلية وتتحسن لحالها."""
        from concurrent.futures import wait as fwait
        t0 = time.perf_counter()
        self.trim()
        uniq = list(dict.fromkeys(texts))
        todo = [t for t in uniq if not self._known(t, ui)]
        futs = []
        if todo and self.use_google and time.time() >= Translator.google_block_until:
            send = [t for t in todo if t not in self.g_pending]
            self.g_pending.update(send)
            futs = [(b, self.pool.submit(self._google_many, b)) for b in self._chunks(send)]
        local = [t for t in todo if t not in self.off_cache]
        if local:
            self.off_cache.update(self._offline_batch(local))
        if futs:
            # إذا المحلي ما اشتغل ننتظر Google أطول
            limit = wait if self.offline is not None else 1.1
            fwait([f for _, f in futs], timeout=max(0.0, limit - (time.perf_counter() - t0)))
            for batch, f in futs:
                if f.done():
                    self._store_google(batch, f)
                else:
                    f.add_done_callback(lambda fut, b=batch: self._google_done(b, fut))
        need_ai = [t for t in uniq if not (self.fixed(t, ui) or t in self.ai_cache)
                   and t not in self.ai_pending]
        if need_ai and self.ai_model and self.ai_enabled and self.ai_ready():
            self.ai_pending.update(need_ai)
            self.ai_queue.put((time.time(), need_ai))
        return [self.best(t, ui) for t in texts]

    # ---------- الذكاء الاصطناعي المحلي (Ollama) ----------
    def _find_model(self):
        try:
            with urllib.request.urlopen(OLLAMA + "/api/tags", timeout=3) as r:
                names = [m["name"] for m in json.load(r).get("models", [])]
        except Exception:
            return None
        for want in AI_MODELS:
            for n in names:
                if n == want or n.split(":")[0] == want:
                    return n
        return None

    # ---------- اختيار محرك التحسين ----------
    cc = None              # ClaudeCode (اشتراكك) إذا مستخدم

    def ai_status(self):
        """(متاح؟, وصف للوحة الخيارات)"""
        if self.cc is not None:
            from claude_code import STATUS_TEXT
            return self.cc.status == "ready", STATUS_TEXT.get(self.cc.status, "")
        if self.ai_model:
            return True, "يحسّن Claude الترجمة بالخلفية (مفتاح API)"
        return False, "ثبّت Claude Code وسجّل دخول باشتراكك عشان تفعّله"

    def ai_ready(self):
        if self.cc is not None:
            return self.cc.status == "ready"
        return bool(self.ai_model)

    def _ai_loop(self):
        cfg = load_config()
        engine = str(cfg.get("ai_engine", "auto")).lower()
        key = (cfg.get("anthropic_api_key") or "").strip() or os.environ.get("ANTHROPIC_API_KEY", "")
        try:
            from claude_code import ClaudeCode, find_cli
            cli = find_cli(cfg.get("claude_code_path") or None)
        except Exception:
            ClaudeCode, cli = None, None
        if engine == "claude_code" or (engine == "auto" and ClaudeCode and (cli or not key)):
            # اشتراكك عبر Claude Code (ما يحتاج مفتاح API)
            self.cc = ClaudeCode(self.AI_PROMPT, cfg.get("claude_code_model") or "haiku",
                                 cfg.get("claude_code_path") or None)
            self.cc.check()
            self.ai_model = "claude-code:" + self.cc.model
            self._ai = self.cc.translate
        elif engine in ("auto", "claude") and key:
            try:
                import anthropic
                self.claude = anthropic.Anthropic(api_key=key, max_retries=2, timeout=60)
                self.ai_model = cfg.get("claude_model") or "claude-opus-5-5"
                self._ai = self._ai_claude
            except Exception:
                return
        elif engine == "ollama":
            self.ai_model = self._find_model()
        if self.on_ai_status:
            self.on_ai_status()
        if not self.ai_model:
            return
        while True:
            try:
                self._ai_round()
            except Exception:
                time.sleep(2)      # ما نخلي خطأ واحد يوقف التحسين للأبد

    def recheck_ai(self):
        """فحص من جديد (مثلًا بعد ما سجّلت دخول في Claude Code) بدون ما يستهلك من اشتراكك."""
        if self.cc is None or self.cc.status == "ready":
            return
        before = self.ai_ready()
        self.cc.check()
        if before != self.ai_ready() and self.on_ai_status:
            self.on_ai_status()

    def _ai_round(self):
        try:
            stamp, texts = self.ai_queue.get(timeout=60)
        except queue.Empty:
            self.recheck_ai()          # كل دقيقة: هل صار مسجّل دخول / مثبّت؟
            return
        time.sleep(0.4)                         # نجمع الأسطر اللي توصل ورا بعض بطلب واحد
        items = [(stamp, texts)]
        while not self.ai_queue.empty():
            items.append(self.ai_queue.get_nowait())
        now = time.time()
        fresh, stale = [], []
        for st, ts in items:
            # نص صار له أكثر من 12 ثانية ينتظر = غالبًا اختفى من الشاشة، ما نضيّع عليه اشتراكك
            (fresh if now - st < 12 else stale).extend(ts)
        for t in stale:
            self.ai_pending.discard(t)
        texts = list(dict.fromkeys(fresh))
        before = self.ai_ready()
        if self.cc is not None and not self.cc.available():
            for t in texts:
                self.ai_pending.discard(t)
            if before != self.ai_ready() and self.on_ai_status:
                self.on_ai_status()
            return
        for i in range(0, len(texts), 30):
            batch = texts[i:i + 30]
            try:
                out = self._ai(batch)
            finally:
                for src in batch:
                    self.ai_pending.discard(src)
            if before != self.ai_ready() and self.on_ai_status:
                self.on_ai_status()             # تغيّرت الحالة (مثلًا يحتاج تسجيل دخول)
            if out:
                for src, dst in zip(batch, out):
                    if isinstance(dst, str) and dst.strip() and ARABIC.search(dst):
                        self.ai_cache[src] = dst.strip()
                if self.on_improved:
                    self.on_improved()
            elif self.cc is not None and not self.ai_ready():
                break

    @staticmethod
    def _parse_ai(content, n):
        m = re.search(r"\{.*\}|\[.*\]", content, re.S)
        if not m:
            return None
        data = json.loads(m.group(0))
        arr = data.get("ar") if isinstance(data, dict) else data
        return arr if isinstance(arr, list) and len(arr) == n else None

    def _ai_claude(self, batch):
        import anthropic
        try:
            resp = self.claude.beta.messages.create(
                model=self.ai_model,
                max_tokens=16000,
                betas=["server-side-fallback-2026-07-01"],
                fallbacks="default",
                output_config={"effort": "low"},
                system=self.AI_PROMPT,
                messages=[{"role": "user", "content": json.dumps(batch, ensure_ascii=False)}],
            )
            if resp.stop_reason == "refusal":
                return None
            text = "".join(b.text for b in resp.content if b.type == "text")
            return self._parse_ai(text, len(batch))
        except (anthropic.APIStatusError, anthropic.APIConnectionError, ValueError):
            return None

    def _ai(self, batch):
        body = {
            "model": self.ai_model, "stream": False, "format": "json", "keep_alive": "10m",
            "options": {"temperature": 0.1, "num_ctx": 4096},
            "messages": [{"role": "system", "content": self.AI_PROMPT},
                         {"role": "user", "content": json.dumps(batch, ensure_ascii=False)}]}
        try:
            req = urllib.request.Request(OLLAMA + "/api/chat", data=json.dumps(body).encode(),
                                         headers={"Content-Type": "application/json"})
            with urllib.request.urlopen(req, timeout=300) as r:
                data = json.loads(json.load(r)["message"]["content"])
            arr = data.get("ar") if isinstance(data, dict) else data
            if isinstance(arr, list) and len(arr) == len(batch):
                return arr
        except Exception:
            pass
        return None


# =====================================================================
#  الاختصارات العامة
# =====================================================================
class Hotkeys(threading.Thread):
    def __init__(self, events: queue.Queue):
        super().__init__(daemon=True)
        self.events = events
        self.tid = None
        self.ready = threading.Event()
        self.failed = []

    def run(self):
        self.tid = ctypes.windll.kernel32.GetCurrentThreadId()
        mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT
        for hid, vk, name in ((HK_FULL, ord("T"), "Ctrl+Alt+T"), (HK_REGION, ord("R"), "Ctrl+Alt+R"),
                              (HK_LIVE, ord("L"), "Ctrl+Alt+L"), (HK_QUIT, ord("Q"), "Ctrl+Alt+Q"),
                              (HK_PANEL, ord("O"), "Ctrl+Alt+O")):
            if not user32.RegisterHotKey(None, hid, mods, vk):
                self.failed.append(name)
        if not user32.RegisterHotKey(None, HK_SUB, mods, ord("S")):
            self.failed.append("Ctrl+Alt+S")
        if not user32.RegisterHotKey(None, HK_SUB_AREA, mods | MOD_SHIFT, ord("S")):
            self.failed.append("Ctrl+Shift+Alt+S")
        self.ready.set()
        msg = wt.MSG()
        while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
            if msg.message == WM_HOTKEY:
                self.events.put(("hotkey", msg.wParam))
            elif msg.message == WM_USER + 1:      # تفعيل Esc
                user32.RegisterHotKey(None, HK_ESC, MOD_NOREPEAT, VK_ESCAPE)
            elif msg.message == WM_USER + 2:      # إلغاء Esc
                user32.UnregisterHotKey(None, HK_ESC)

    def esc(self, on: bool):
        if self.tid:
            user32.PostThreadMessageW(self.tid, WM_USER + (1 if on else 2), 0, 0)


# =====================================================================
#  الواجهة
# =====================================================================
def shot_image(shot):
    """لقطة mss -> صورة PIL RGB (بدون نسخ إضافي)."""
    return Image.frombuffer("RGB", shot.size, bytes(shot.raw), "raw", "BGRX", 0, 1)


def thumb(shot):
    """صورة مصغرة جدًا للمقارنة: هل تغيّر المشهد ورا الترجمة؟"""
    import numpy as np
    w, h = shot.size
    return np.frombuffer(shot.raw, np.uint8).reshape(h, w, 4)[::16, ::16, 1].astype(np.int16)


class App:
    def __init__(self):
        self.root = tk.Tk()
        self.root.withdraw()
        self.debug_visible = DEBUG_VISIBLE
        self.events = queue.Queue()
        self.ocr = Ocr()
        cfg = load_config()
        self.style = Style(glass=bool(cfg["glass"]), dim=int(cfg["dim"]), font_scale=int(cfg["font_scale"]))
        self.renderer = Renderer()
        self.tr = Translator(on_improved=lambda: self.events.put(("improved", None)),
                             on_ai_status=lambda: self.events.put(("panel_refresh", None)))
        self.tr.ai_enabled = bool(cfg["ai"])
        self.hk = Hotkeys(self.events)
        self.hk.start()
        self.hk.ready.wait(2)

        self.layer = LayeredWindow(exclude_from_capture=not DEBUG_VISIBLE)
        self.toast_layer = LayeredWindow(exclude_from_capture=not DEBUG_VISIBLE)
        self.toast_job = None
        self.panel = Panel(self)

        self.shown = False
        self.busy = False
        self.live = False
        self.sub_on = False
        self.area = None          # {"left","top","width","height"} أو None = الشاشة اللي فيها الماوس
        self.last_hash = None
        self.gen = 0
        # آخر شي انعرض (عشان نعيد رسمه لما توصل ترجمة أدق أو يتغير الشكل)
        self.cur = None           # dict(blocks, bg, origin, limits)

        self.root.after(50, self._pump)
        self.root.after(1000, self._keep_on_top)
        threading.Thread(target=self._wait_show_signal, daemon=True).start()
        if self.hk.failed:
            self.toast("تعذر تسجيل: " + "، ".join(self.hk.failed) + " (مستخدمة من برنامج ثاني)", 5000, False)
        if cfg["show_panel"]:
            self.panel.show()
        elif not self.hk.failed:
            self.toast("المترجم يعمل  •  Ctrl+Alt+O للخيارات", 3500, True)

    # ---------- إشعارات ----------
    def toast(self, text, ms=1800, state=None):
        img = self.renderer.toast(text, state)
        with grabber() as s:
            m = self._monitor_at_cursor(s)
        x = m["left"] + (m["width"] - img.width) // 2
        y = m["top"] + m["height"] - img.height - 80
        self.toast_layer.show(img, x, y)
        if self.toast_job:
            self.root.after_cancel(self.toast_job)
        self.toast_job = self.root.after(ms, self.toast_layer.hide) if ms else None

    def hide_toast(self):
        if self.toast_job:
            self.root.after_cancel(self.toast_job)
            self.toast_job = None
        self.toast_layer.hide()

    # ---------- حالة الأوضاع ----------
    def clear(self):
        """يخفي الترجمة الظاهرة (بدون ما يوقف الأوضاع)."""
        self.layer.hide()
        self.cur = None
        self.shown = False

    def stop_all(self):
        self.sub_on = False
        self.live = False
        self.gen += 1
        self.busy = False          # العامل القديم نتيجته تنرمى (gen تغيّر)
        self.clear()
        self.hk.esc(False)
        self.panel.refresh()

    def quit(self):
        self.root.destroy()
        os._exit(0)

    # ---------- خيارات اللوحة ----------
    def panel_state(self):
        return {"sub": self.sub_on, "live": self.live, "google": self.tr.use_google,
                "ai": self.tr.ai_enabled and self.tr.ai_ready(),
                "ai_enabled": self.tr.ai_ready(),
                "ai_desc": self.tr.ai_status()[1],
                "glass": self.style.glass, "dim": self.style.dim,
                "font_scale": self.style.font_scale, "show_panel": bool(load_config()["show_panel"])}

    def set_option(self, key, value, save=True):
        names = {"google": "ترجمة Google", "ai": "تحسين الذكاء الاصطناعي", "glass": "الخلفية الزجاجية",
                 "show_panel": "فتح اللوحة عند التشغيل"}
        if key == "google":
            self.tr.use_google = bool(value)
        elif key == "ai":
            self.tr.ai_enabled = bool(value)
        elif key == "glass":
            self.style.glass = bool(value)
        elif key == "dim":
            self.style.dim = int(value)
        elif key == "font_scale":
            self.style.font_scale = int(value)
        if save:
            save_config({key: value})
        if key in ("glass", "dim", "font_scale"):
            if not getattr(self, "_style_job", None):
                self._style_job = self.root.after(50, self._apply_style)
        if key in names:
            self.toast(f"{names[key]}: {'مفعّل' if value else 'متوقف'}", 1300, bool(value))
            self.panel.refresh()

    # ---------- الأوامر ----------
    def _pump(self):
        latest_bg = None
        try:
            while True:
                kind, val = self.events.get_nowait()
                if kind == "bg":
                    latest_bg = val
                    continue
                if kind == "hotkey":
                    self.on_hotkey(val)
                elif kind == "result":
                    self.show_result(*val)
                elif kind == "panel_refresh":
                    self.panel.refresh()
                elif kind == "show_panel":
                    self.open_panel()
                elif kind == "improved":
                    self.improved()
                elif kind == "error":
                    self.busy = False
                    now = time.time()
                    if now - getattr(self, "_last_err", 0) > 10:      # بدون إزعاج متكرر
                        self._last_err = now
                        self.toast("خطأ: " + val, 4000, False)
        except queue.Empty:
            pass
        if latest_bg is not None:
            self.refresh_bg(*latest_bg)
        self.root.after(25, self._pump)

    def on_hotkey(self, hid):
        if hid == HK_QUIT:
            self.quit()
        elif hid == HK_ESC:
            self.stop_all()
            self.toast("أُخفيت الترجمة", 900)
        elif hid == HK_FULL:
            self.translate_screen(toggle=True)
        elif hid == HK_REGION:
            self.translate_region()
        elif hid == HK_SUB:
            self.toggle_subtitles()
        elif hid == HK_SUB_AREA:
            self.pick_subtitle_area()
        elif hid == HK_LIVE:
            self.toggle_live()
        elif hid == HK_PANEL:
            # مفتوحة وقدامك = تتسكّر؛ مسكّرة أو مدفونة ورا نافذة ثانية = تطلع قدام
            if self.panel.in_front():
                self.panel.hide()
            else:
                self.open_panel()

    def translate_screen(self, toggle=False):
        if toggle and self.shown and not self.live and not self.sub_on:
            self.stop_all()
            return
        self.stop_all()
        self.area = None
        self.run_once()

    def translate_region(self):
        self.stop_all()
        self.select_region(lambda a: (setattr(self, "area", a), self.run_once()))

    def pick_subtitle_area(self):
        self.stop_all()

        def chosen(a):
            save_config({"subtitle_area": a})
            self.toggle_subtitles(True, a)
        self.select_region(chosen)

    def toggle_subtitles(self, on=None, area=None):
        on = (not self.sub_on) if on is None else bool(on)
        if not on:
            self.stop_all()
            self.toast("ترجمة الأفلام: متوقفة", 1300, False)
            return
        self.stop_all()
        self.start_subtitles(area or load_config().get("subtitle_area"))
        self.panel.refresh()

    def toggle_live(self, on=None):
        on = (not self.live) if on is None else bool(on)
        self.stop_all()
        if not on:
            self.toast("الوضع المباشر: متوقف", 1300, False)
            return
        self.start_live()
        self.panel.refresh()

    # ---------- وضع الترجمة النصية (أفلام/فيديو) ----------
    def start_subtitles(self, area=None):
        with grabber() as s:
            m = self._monitor_at_cursor(s)
        if not area:
            # الافتراضي: الثلث السفلي من الشاشة اللي فيها الماوس
            area = {"left": m["left"], "top": m["top"] + int(m["height"] * 0.62),
                    "width": m["width"], "height": int(m["height"] * 0.36)}
        self.sub_on = True
        self.toast("ترجمة الأفلام: مفعّلة  •  Ctrl+Alt+S للإيقاف", 2200, True)
        gen = self.gen
        threading.Thread(target=self._sub_loop, args=(gen, area), daemon=True).start()

    def _sub_loop(self, gen, area):
        area = {k: int(area[k]) for k in ("left", "top", "width", "height")}
        limits = self._limits_for(area)
        last_key, empty = None, 0
        prev_mask, last_ocr, last_full, last_score, last_shown = None, 0.0, 0.0, 0.0, 0.0
        showing, prev_thumb, last_bg = None, None, 0.0       # الترجمة الظاهرة حاليًا (لتحديث الخلفية الزجاجية)
        with grabber() as s:
            while self.sub_on and gen == self.gen:
                t0 = time.perf_counter()
                try:
                    shot = s.grab(area)
                    # فحص رخيص: هل تغيرت البكسلات الفاتحة (حروف الترجمة)؟
                    mask = text_mask(shot)
                    confirming_empty = empty == 1 and last_key is not None
                    too_soon = t0 - last_ocr < SUB_MIN_GAP
                    if (prev_mask is not None and not confirming_empty
                            and (too_soon or (t0 - last_ocr < SUB_FORCE_OCR
                                              and not mask_changed(prev_mask, mask)))):
                        # نفس الجملة: نحدّث الخلفية الزجاجية بس إذا المشهد ورا تحرك
                        if showing and self.style.glass:
                            th = thumb(shot)
                            if (prev_thumb is None or np_absdiff(prev_thumb, th) > 4) and t0 - last_bg > 0.35:
                                last_bg = t0
                                prev_thumb = th
                                self.events.put(("bg", (gen, shot_image(shot), (area["left"], area["top"]))))
                        time.sleep(max(0.0, SUB_INTERVAL - (time.perf_counter() - t0)))
                        continue
                    prev_mask, last_ocr = mask, t0
                    full = t0 - last_full > SUB_FULL_EVERY
                    lines = read_subtitle(self.ocr, shot)
                    if not lines and full:          # احتياط: ترجمة بدون حد غامق
                        last_full = t0
                        lines = read_subtitle(self.ocr, shot, full=True)
                    # نشيل القراءات المشوّهة (الخلفية المتحركة تخرب الـOCR أحيانًا)
                    blocks = [b for b in subtitle_blocks(lines, area["height"])
                              if ocr_quality(b["text"]) >= 0.6]
                    key = " | ".join(b["text"].lower() for b in blocks)
                    if not blocks:
                        empty += 1
                        if empty >= 2 and last_key is not None:
                            last_key, showing = None, None
                            self.events.put(("result", (gen, True, [], None, None, limits)))
                    else:
                        empty = 0
                        # نفس الترجمة انقرأت مرة ثانية؟ نبدّلها بس إذا القراءة الجديدة أنظف/أكمل
                        score = ocr_score(key)
                        same = last_key is not None and (
                            similar(key, last_key) >= 0.5
                            # قراءة أسوأ بعد أقل من 1.2 ثانية = غالبًا نفس الترجمة انقرأت غلط
                            or (t0 - last_shown < 1.2 and score < last_score))
                        if not same or score > last_score * 1.08:
                            trans = self.tr.translate([b["text"] for b in blocks], ui=False)
                            for b, t in zip(blocks, trans):
                                b["ar"] = t
                            if any(trans):
                                last_key, showing, last_score, last_shown = key, blocks, score, t0
                                prev_thumb = thumb(shot)
                                if self.sub_on and gen == self.gen:
                                    self.events.put(("result", (gen, True, blocks, shot_image(shot),
                                                                (area["left"], area["top"]), limits)))
                except Exception as e:
                    self.events.put(("error", str(e)[:120]))
                    time.sleep(1)
                time.sleep(max(0.0, SUB_INTERVAL - (time.perf_counter() - t0)))

    # ---------- الوضع المباشر ----------
    def start_live(self):
        self.live = True
        self.last_hash = None
        self.toast("الوضع المباشر: مفعّل  •  Ctrl+Alt+L للإيقاف", 2000, True)
        self._live_tick(self.gen)

    def _live_tick(self, gen):
        if not self.live or gen != self.gen:
            return
        if not self.busy:
            self.run_once(live=True)
        self.root.after(int(LIVE_INTERVAL * 1000), lambda: self._live_tick(gen))

    # ---------- الشاشات ----------
    def _monitor_at_cursor(self, s):
        pt = wt.POINT()
        user32.GetCursorPos(ctypes.byref(pt))
        for m in s.monitors[1:]:
            if m["left"] <= pt.x < m["left"] + m["width"] and m["top"] <= pt.y < m["top"] + m["height"]:
                return m
        return s.monitors[1]

    def _limits_for(self, area):
        cx, cy = area["left"] + area["width"] / 2, area["top"] + area["height"] / 2
        with grabber() as s:
            mons = s.monitors[1:]
        for m in mons:
            if m["left"] <= cx < m["left"] + m["width"] and m["top"] <= cy < m["top"] + m["height"]:
                return (m["left"], m["top"], m["left"] + m["width"], m["top"] + m["height"])
        m = mons[0]
        return (m["left"], m["top"], m["left"] + m["width"], m["top"] + m["height"])

    # ---------- ترجمة لقطة وحدة ----------
    def run_once(self, live=False):
        if self.busy:
            return
        self.busy = True
        gen = self.gen
        if not live:
            self.toast("جاري الترجمة…", 0)
        threading.Thread(target=self._work, args=(gen, live), daemon=True).start()

    def _work(self, gen, live):
        try:
            with grabber() as s:
                area = self.area or self._monitor_at_cursor(s)
                area = {k: int(area[k]) for k in ("left", "top", "width", "height")}
                shot = s.grab(area)
            digest = hashlib.md5(shot.raw[::7]).hexdigest()
            if live and digest == self.last_hash:
                if gen == self.gen:
                    self.busy = False
                return
            self.last_hash = digest
            blocks = group_blocks(self.ocr.read(shot))
            trans = self.tr.translate([b["text"] for b in blocks]) if blocks else []
            for b, t in zip(blocks, trans):
                b["ar"] = t
            self.events.put(("result", (gen, live, blocks, shot_image(shot),
                                        (area["left"], area["top"]), self._limits_for(area))))
        except Exception as e:
            self.events.put(("error", str(e)[:120]))

    # ---------- الرسم ----------
    def _render(self):
        c = self.cur
        if not c:
            self.layer.hide()
            return False
        out = self.renderer.compose(c["blocks"], c["bg"], c["origin"], self.style, c["limits"])
        if out is None:
            self.layer.hide()
            return False
        img, x, y = out
        self.layer.show(img, x, y)
        return True

    def show_result(self, gen, live, blocks, bg, origin, limits):
        if gen != self.gen:
            return
        self.busy = False
        if not live:
            self.hide_toast()
        blocks = [b for b in blocks if b.get("ar")]
        if not blocks:
            self.clear()
            if not live:
                self.toast("ما لقيت نص إنجليزي هنا", 1500, False)
                self.hk.esc(False)
            return
        self.cur = {"blocks": blocks, "bg": bg, "origin": origin, "limits": limits}
        self.shown = self._render()
        # Esc يخفي الترجمة فقط للترجمة الثابتة (مو وقت اللعب/الأفلام عشان ما ناخذه من اللعبة)
        self.hk.esc(not (self.sub_on or self.live))

    def refresh_bg(self, gen, bg, origin):
        """المشهد ورا ترجمة الفيلم تحرك: نحدّث التمويه عشان يطابق الفيديو."""
        if gen != self.gen or not self.cur or not self.style.glass:
            return
        self.cur["bg"], self.cur["origin"] = bg, origin
        self._render()

    def _apply_style(self):
        self._style_job = None
        if self.cur and not self.cur.get("preview"):
            self.redraw()
        else:
            self.preview()

    def redraw(self):
        if self.cur:
            self._render()

    def preview(self):
        """معاينة حيّة لشكل الترجمة وأنت تغيّر الإعدادات (لما ما فيه ترجمة ظاهرة)."""
        with grabber() as s:
            m = self._monitor_at_cursor(s)
            lh = max(28, m["height"] // 30)
            w = m["width"] // 3
            x0 = m["left"] + (m["width"] - w) // 2
            y0 = m["top"] + int(m["height"] * 0.80)
            area = {"left": x0 - 60, "top": y0 - 40, "width": w + 120, "height": lh + 80}
            shot = s.grab(area)
        block = {"x0": x0, "y0": y0, "x1": x0 + w, "y1": y0 + lh, "lh": lh, "sub": True,
                 "text": "", "ar": "هذا مثال على شكل الترجمة — Preview 123"}
        self.cur = {"blocks": [block], "bg": shot_image(shot), "origin": (area["left"], area["top"]),
                    "limits": (m["left"], m["top"], m["left"] + m["width"], m["top"] + m["height"]),
                    "preview": True}
        self._render()
        if getattr(self, "_preview_job", None):
            self.root.after_cancel(self._preview_job)

        def end():
            self._preview_job = None
            if self.cur and self.cur.get("preview"):
                self.clear()
        self._preview_job = self.root.after(1800, end)

    def improved(self):
        """وصلت ترجمة أدق (Google متأخر / الذكاء الاصطناعي): نحدّث الصناديق الظاهرة."""
        if not self.cur:
            return
        changed = False
        for b in self.cur["blocks"]:
            new = self.tr.best(b["text"], ui=not b.get("sub"))
            if new and new != b.get("ar"):
                b["ar"] = new
                changed = True
        if changed:
            self._render()

    # ---------- تحديد منطقة ----------
    def select_region(self, done):
        with grabber() as s:
            v = s.monitors[0]
        sel = tk.Toplevel(self.root)
        sel.overrideredirect(True)
        sel.attributes("-topmost", True)
        sel.attributes("-alpha", 0.30)
        sel.configure(bg="black", cursor="crosshair")
        sel.geometry(f"{v['width']}x{v['height']}+{v['left']}+{v['top']}")
        cv = tk.Canvas(sel, bg="black", highlightthickness=0, cursor="crosshair")
        cv.pack(fill="both", expand=True)
        st = {}

        def finish():
            self.hide_toast()
            sel.destroy()

        def down(e):
            st["x"], st["y"] = e.x, e.y
            st["r"] = cv.create_rectangle(e.x, e.y, e.x, e.y, outline="#60a5fa", width=3, fill="#1e3a8a")

        def move(e):
            if "r" in st:
                cv.coords(st["r"], st["x"], st["y"], e.x, e.y)

        def up(e):
            if "x" not in st:
                return
            x0, x1 = sorted((st["x"], e.x)); y0, y1 = sorted((st["y"], e.y))
            finish()
            if x1 - x0 > 10 and y1 - y0 > 8:
                self.root.after(80, lambda: done({"left": x0 + v["left"], "top": y0 + v["top"],
                                                   "width": x1 - x0, "height": y1 - y0}))

        cv.bind("<ButtonPress-1>", down)
        cv.bind("<B1-Motion>", move)
        cv.bind("<ButtonRelease-1>", up)
        sel.bind("<Escape>", lambda e: finish())
        sel.focus_force()
        sel.grab_set()
        self.root.after(30, lambda: self.toast("اسحب بالماوس على المنطقة اللي تبي تترجمها  •  Esc للإلغاء", 0))

    def _wait_show_signal(self):
        """لو شغّلت start.vbs والبرنامج شغال أصلًا: النسخة الثانية ترسل إشارة، وهنا نفتح اللوحة."""
        k32 = ctypes.windll.kernel32
        k32.CreateEventW.restype = wt.HANDLE
        k32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
        ev = k32.CreateEventW(None, False, False, SHOW_EVENT)
        if not ev:
            return
        while True:
            if k32.WaitForSingleObject(ev, 0xFFFFFFFF) == 0:
                self.events.put(("show_panel", None))

    def _keep_on_top(self):
        self.layer.raise_top()
        self.toast_layer.raise_top()
        self.root.after(1000, self._keep_on_top)

    def open_panel(self):
        self.panel.show()
        # نتأكد من حالة Claude Code (يمكن سجّلت دخول قبل شوي) بخيط جانبي
        threading.Thread(target=self.tr.recheck_ai, daemon=True).start()

    def run(self):
        self.root.mainloop()


SHOW_EVENT = "ArabicScreenTranslator_ShowPanel"


def signal_running_instance():
    k32 = ctypes.windll.kernel32
    k32.OpenEventW.restype = wt.HANDLE
    k32.SetEvent.argtypes = [wt.HANDLE]
    EVENT_MODIFY_STATE = 0x2
    ev = k32.OpenEventW(EVENT_MODIFY_STATE, False, SHOW_EVENT)
    if ev:
        k32.SetEvent(ev)
        k32.CloseHandle(wt.HANDLE(ev))


if __name__ == "__main__":
    # نسخة وحدة فقط؛ لو البرنامج شغال أصلًا نطلب منه يفتح لوحة الخيارات بدل ما نطلع بصمت
    mutex = ctypes.windll.kernel32.CreateMutexW(None, False, "ArabicScreenTranslator_Mutex")
    if ctypes.windll.kernel32.GetLastError() == 183:
        signal_running_instance()
        sys.exit(0)
    # أولوية أقل من اللعبة: البرنامج ياخذ وقت المعالج الفاضي فقط، فما يأثر على الفريمات
    BELOW_NORMAL_PRIORITY_CLASS = 0x4000
    k32 = ctypes.windll.kernel32
    k32.GetCurrentProcess.restype = wt.HANDLE
    k32.SetPriorityClass.argtypes = [wt.HANDLE, wt.DWORD]
    try:
        k32.SetPriorityClass(k32.GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS)
    except Exception:
        pass
    App().run()
