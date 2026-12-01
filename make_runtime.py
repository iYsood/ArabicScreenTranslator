# -*- coding: utf-8 -*-
"""
يبني runtime\\ArabicScreenTranslator.exe: نسخة من pythonw.exe باسم ووصف خاص،
عشان يظهر في Task Manager باسم «مترجم الشاشة» بدل «Python».
شغّله مرة وحدة (أو بعد ما تحدّث بايثون):  python make_runtime.py
"""
import ctypes
import ctypes.wintypes as wt
import os
import shutil
import struct
import sys

APP_DIR = os.path.dirname(os.path.abspath(__file__))
RUNTIME = os.path.join(APP_DIR, "runtime")
EXE_NAME = "ArabicScreenTranslator.exe"
DESCRIPTION = "مترجم الشاشة الفوري"
PRODUCT = "مترجم الشاشة (Arabic Screen Translator)"
VERSION = (3, 0, 0, 0)

base = sys.base_prefix
ver = f"{sys.version_info.major}{sys.version_info.minor}"


# ---------- 1) نسخ الملفات ----------
def copy_files():
    os.makedirs(RUNTIME, exist_ok=True)
    shutil.copy2(os.path.join(base, "pythonw.exe"), os.path.join(RUNTIME, EXE_NAME))
    for dll in (f"python{ver}.dll", "python3.dll", "vcruntime140.dll", "vcruntime140_1.dll"):
        src = os.path.join(base, dll)
        if os.path.exists(src):
            shutil.copy2(src, os.path.join(RUNTIME, dll))
    # ._pth: يحدد مسارات بايثون بالضبط (المكتبة القياسية + مكان الحزم + مجلد البرنامج)
    user_site = os.path.join(os.environ["APPDATA"], "Python", f"Python{ver}", "site-packages")
    lines = [os.path.join(base, f"python{ver}.zip"), os.path.join(base, "DLLs"),
             os.path.join(base, "Lib"), base, os.path.join(base, "Lib", "site-packages"),
             user_site, "..", "import site"]
    with open(os.path.join(RUNTIME, f"python{ver}._pth"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


# ---------- 2) معلومات الإصدار (اللي يقرأها Task Manager) ----------
def _pad(b):
    return b + b"\0" * ((4 - len(b) % 4) % 4)


def _node(key, value=b"", wtype=1, children=b"", value_len=None):
    k = (key + "\0").encode("utf-16-le")
    head_len = 6 + len(k)
    body = _pad(b"\0" * 6 + k)[head_len:]          # حشو بعد المفتاح
    v = _pad(value) if value else b""
    total = head_len + len(body) + len(v) + len(children)
    if value_len is None:
        value_len = len(value) // 2 if wtype == 1 else len(value)
    return _pad(struct.pack("<HHH", total, value_len, wtype) + k + body + v + children)


def _string(key, val):
    data = (val + "\0").encode("utf-16-le")
    return _node(key, data, 1)


def version_blob():
    a, b, c, d = VERSION
    fixed = struct.pack("<13I", 0xFEEF04BD, 0x00010000, (a << 16) | b, (c << 16) | d,
                        (a << 16) | b, (c << 16) | d, 0x3F, 0, 0x40004, 1, 0, 0, 0)
    vs = f"{a}.{b}.{c}.{d}"
    strings = b"".join(_string(k, v) for k, v in (
        ("FileDescription", DESCRIPTION), ("ProductName", PRODUCT), ("FileVersion", vs),
        ("ProductVersion", vs), ("InternalName", "ArabicScreenTranslator"),
        ("OriginalFilename", EXE_NAME), ("CompanyName", "مترجم الشاشة")))
    table = _node("040904B0", children=strings, wtype=1, value_len=0)
    sfi = _node("StringFileInfo", children=table, wtype=1, value_len=0)
    var = _node("Translation", struct.pack("<HH", 0x0409, 1200), wtype=0)
    vfi = _node("VarFileInfo", children=var, wtype=1, value_len=0)
    return _node("VS_VERSION_INFO", fixed, wtype=0, children=sfi + vfi)


def set_version(path):
    k = ctypes.windll.kernel32
    k.BeginUpdateResourceW.restype = wt.HANDLE
    k.BeginUpdateResourceW.argtypes = [wt.LPCWSTR, wt.BOOL]
    k.UpdateResourceW.argtypes = [wt.HANDLE, ctypes.c_void_p, ctypes.c_void_p, wt.WORD,
                                  ctypes.c_void_p, wt.DWORD]
    k.EndUpdateResourceW.argtypes = [wt.HANDLE, wt.BOOL]
    RT_VERSION, ID = 16, 1
    blob = version_blob()
    h = k.BeginUpdateResourceW(path, False)
    if not h:
        raise OSError("BeginUpdateResource failed")
    # نفس اللغة (إنجليزي 0x409) = يستبدل معلومات الإصدار الأصلية
    buf = ctypes.create_string_buffer(blob)
    if not k.UpdateResourceW(h, RT_VERSION, ID, 0x0409, buf, len(blob)):
        k.EndUpdateResourceW(h, True)
        raise OSError("UpdateResource failed")
    if not k.EndUpdateResourceW(h, False):
        raise OSError("EndUpdateResource failed")


if __name__ == "__main__":
    copy_files()
    exe = os.path.join(RUNTIME, EXE_NAME)
    set_version(exe)
    print("OK:", exe)
