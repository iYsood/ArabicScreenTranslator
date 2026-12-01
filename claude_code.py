# -*- coding: utf-8 -*-
"""
تحسين الترجمة عبر اشتراك Claude (Max/Pro) باستخدام أداة Claude Code الرسمية على جهازك.

- ما يحتاج مفتاح API: يستخدم تسجيل دخولك في Claude Code.
- نشيل ANTHROPIC_API_KEY من بيئة التشغيل، لأنه لو موجود Claude Code يستخدمه بدل اشتراكك (ويحاسبك عليه).
- يشتغل بالخلفية فقط: الترجمة الأولى تبقى فورية (Google/المحلي)، وهذا يحسّنها بعد ثواني.
- نموذج Haiku افتراضيًا: الأسرع والأخف على حدود اشتراكك.
"""
import json
import os
import re
import shutil
import subprocess
import time

CREATE_NO_WINDOW = 0x08000000
BELOW_NORMAL_PRIORITY_CLASS = 0x4000
WORK_DIR = os.path.join(os.environ.get("LOCALAPPDATA", os.path.expanduser("~")), "ArabicScreenTranslator")

# حالات المحرك (تظهر في لوحة الخيارات)
MISSING, LOGIN, READY, ERROR = "missing", "login", "ready", "error"
STATUS_TEXT = {
    MISSING: "Claude Code غير مثبت — شوف README",
    LOGIN: "لازم تسجّل دخول: شغّل claude مرة وسجّل",
    READY: "يحسّن الترجمة بالخلفية عبر اشتراكك (Claude Code)",
    ERROR: "Claude Code ما رد — بنعيد المحاولة بعد شوي",
}
AUTH_HINTS = re.compile(r"log ?in|/login|auth|credential|unauthori[sz]ed|401|invalid api key|oauth", re.I)

# خيارات اختيارية: لو نسخة Claude Code قديمة وما تعرفها، نشيلها ونكمل
OPTIONAL_FLAGS = [["--safe-mode"], ["--no-session-persistence"], ["--disallowedTools", "mcp__*"],
                  ["--permission-mode", "dontAsk"], ["--max-turns", "1"]]


def find_cli(custom=None):
    """يدور على أداة claude: المسار من الإعدادات، ثم PATH، ثم أماكن التثبيت المعروفة."""
    cands = [custom] if custom else []
    w = shutil.which("claude")
    if w:
        cands.append(w)
    home = os.path.expanduser("~")
    cands += [os.path.join(home, ".local", "bin", "claude.exe"),
              os.path.join(os.environ.get("APPDATA", ""), "npm", "claude.cmd"),
              os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "claude", "claude.exe")]
    for c in cands:
        if c and os.path.isfile(c):
            return c
    return None


class ClaudeCode:
    def __init__(self, system_prompt, model="haiku", path=None, timeout=60):
        self.model = model or "haiku"
        self.timeout = timeout
        self.cli = find_cli(path)
        self.flags = [f[:] for f in OPTIONAL_FLAGS]
        self.status = MISSING if not self.cli else READY
        self.detail = ""
        self.retry_at = 0.0
        os.makedirs(WORK_DIR, exist_ok=True)       # مجلد فاضي: ما يقرأ CLAUDE.md أو ملفات مشروع
        self.system_prompt = system_prompt

    # ---------- تشغيل ----------
    def _env(self):
        env = dict(os.environ)
        for k in ("ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"):
            env.pop(k, None)          # لازم يستخدم اشتراكك، مو مفتاح API
        return env

    def _cmd(self, args):
        if self.cli.lower().endswith((".cmd", ".bat")):
            return ["cmd.exe", "/d", "/c", self.cli] + args
        return [self.cli] + args

    def _run(self, args, stdin_text=None, timeout=None):
        return subprocess.run(
            self._cmd(args), input=stdin_text, capture_output=True, text=True, encoding="utf-8",
            errors="replace", cwd=WORK_DIR, env=self._env(), timeout=timeout or self.timeout,
            creationflags=CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS)

    def check(self):
        """فحص سريع بدون ما يستهلك من اشتراكك: مثبّت؟ مسجّل دخول؟"""
        if not self.cli:
            self.cli = find_cli()
            if not self.cli:
                self.status = MISSING
                return self.status
        try:
            r = self._run(["auth", "status", "--text"], timeout=20)
            out = (r.stdout + r.stderr).lower()
            if r.returncode != 0 and ("unknown" in out or "error: unknown command" in out):
                self.status = READY        # نسخة ما فيها الأمر: نعرف من أول طلب
            elif r.returncode != 0 or re.search(r"not (logged|signed) in|no credentials|log ?in required", out):
                self.status = LOGIN
            else:
                self.status = READY
        except Exception as e:
            self.status, self.detail = ERROR, str(e)[:200]
        return self.status

    def available(self):
        if self.status in (READY,):
            return True
        if time.time() >= self.retry_at and self.status in (ERROR, LOGIN):
            self.check()                    # بعد فترة نعيد الفحص (يمكن سجّلت دخول)
            self.retry_at = time.time() + 120
            return self.status == READY
        return False

    # ---------- ترجمة ----------
    def translate(self, batch):
        """batch: قائمة نصوص إنجليزية. يرجع قائمة ترجمات بنفس العدد أو None."""
        if not self.cli or not batch:
            return None
        base = ["-p", "Translate the JSON array given on stdin. Follow the system prompt exactly.",
                "--model", self.model, "--output-format", "json",
                "--system-prompt", self.system_prompt, "--tools", ""]
        payload = json.dumps(batch, ensure_ascii=False)
        for _ in range(len(OPTIONAL_FLAGS) + 1):
            args = base + [x for f in self.flags for x in f]
            try:
                r = self._run(args, payload)
            except subprocess.TimeoutExpired:
                self.status, self.retry_at = ERROR, time.time() + 60
                return None
            except Exception as e:
                self.status, self.detail, self.retry_at = ERROR, str(e)[:200], time.time() + 60
                return None
            err = (r.stderr or "")
            # خيار غير معروف بهالنسخة: نشيله ونعيد
            bad = re.search(r"unknown option '?(--[\w-]+)", err, re.I)
            if r.returncode != 0 and bad:
                name = bad.group(1)
                before = len(self.flags)
                self.flags = [f for f in self.flags if f[0] != name]
                if len(self.flags) < before:
                    continue
            return self._parse(r, len(batch))
        return None

    def _parse(self, r, n):
        out = (r.stdout or "").strip()
        data = None
        for line in reversed(out.splitlines()):     # آخر سطر JSON هو النتيجة
            line = line.strip()
            if line.startswith("{"):
                try:
                    data = json.loads(line)
                    break
                except ValueError:
                    continue
        if data is None:
            try:
                data = json.loads(out)
            except ValueError:
                data = None
        text = ""
        if isinstance(data, dict):
            text = str(data.get("result") or "")
            if data.get("is_error") or (data.get("subtype") not in (None, "success")):
                msg = text + " " + json.dumps(data.get("errors") or "", ensure_ascii=False)
                self._fail(msg + " " + (r.stderr or ""))
                return None
        elif r.returncode != 0:
            self._fail((r.stderr or "") + out)
            return None
        else:
            text = out
        arr = self._extract(text, n)
        if arr is None:
            return None
        self.status = READY
        return arr

    def _fail(self, msg):
        if AUTH_HINTS.search(msg or ""):
            self.status = LOGIN
        else:
            self.status = ERROR
        self.detail = (msg or "")[:300]
        self.retry_at = time.time() + (120 if self.status == LOGIN else 30)

    @staticmethod
    def _extract(content, n):
        m = re.search(r"\{.*\}|\[.*\]", content or "", re.S)
        if not m:
            return None
        try:
            data = json.loads(m.group(0))
        except ValueError:
            return None
        arr = data.get("ar") if isinstance(data, dict) else data
        return arr if isinstance(arr, list) and len(arr) == n else None
