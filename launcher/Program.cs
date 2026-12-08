using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ArabicScreenTranslator.Launcher;

/// <summary>ملف التشغيل: إذا .NET Desktop Runtime ناقص يشغّل مثبته المرفق، وبعدها يفتح البرنامج.</summary>
static class Program
{
    const int Major = 11;

    [STAThread]
    static int Main(string[] args)
    {
        // ضغطة ثانية والتثبيت لسا شغّال: ما نفتح مثبت ثاني
        using var mutex = new Mutex(true, "ArabicScreenTranslator.Launcher", out bool first);
        if (!first) return 0;
        try
        {
            if (!RuntimeInstalled())
            {
                int code = InstallRuntime();
                if (!RuntimeInstalled())
                {
                    Error($"ما اكتمل تثبيت .NET Desktop Runtime {Major}، والبرنامج ما يشتغل بدونه.\n"
                        + $"شغّل البرنامج مرة ثانية ووافق على التثبيت.\n\nرمز الخطأ: {code}");
                    return 1;
                }
            }
            var start = new ProcessStartInfo(ExtractApp(), string.Join(" ", args.Select(Quote))) { UseShellExecute = false };
            // هذي المتغيرات تخلي البرنامج يدور .NET بمكان غير اللي فحصناه
            start.EnvironmentVariables.Remove("DOTNET_ROOT");
            start.EnvironmentVariables.Remove("DOTNET_ROOT_X64");
            Process.Start(start)!.Dispose();
            return 0;
        }
        catch (Exception e)
        {
            Error("تعذّر تشغيل البرنامج:\n" + e.Message);
            return 1;
        }
    }

    static bool RuntimeInstalled()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = hklm.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
        return key?.GetValue("InstallLocation") is string root
            && Has(root, @"host\fxr", v => v.Major >= Major)
            && Has(root, @"shared\Microsoft.NETCore.App", v => v.Major == Major)
            && Has(root, @"shared\Microsoft.WindowsDesktop.App", v => v.Major == Major);
    }

    // النسخ التجريبية (11.0.0-rc.1) ما تنحسب: Version.TryParse يرفضها
    static bool Has(string root, string folder, Func<Version, bool> ok)
    {
        string path = Path.Combine(root, folder);
        return Directory.Exists(path) && Directory.GetDirectories(path)
            .Any(d => Version.TryParse(Path.GetFileName(d), out var v) && ok(v));
    }

    static int InstallRuntime()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ast-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "windowsdesktop-runtime-win-x64.exe");
            Extract("runtime", exe);
            using var p = Process.Start(new ProcessStartInfo(exe, "/install /passive /norestart") { UseShellExecute = true })!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode; } // مثل رفض نافذة الصلاحيات
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>يفك البرنامج مرة وحدة لكل إصدار، ويحذف الإصدارات القديمة.</summary>
    static string ExtractApp()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ArabicScreenTranslator", "app");
        string dir = Path.Combine(root, Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString("N"));
        string exe = Path.Combine(dir, "ArabicScreenTranslator.exe");
        if (!File.Exists(exe))
        {
            Directory.CreateDirectory(dir);
            string part = exe + ".part"; // لو انقطع النسخ ما يبقى ملف ناقص باسم البرنامج
            Extract("app", part);
            File.Move(part, exe);
        }
        foreach (string old in Directory.GetDirectories(root).Where(d => d != dir))
            try { Directory.Delete(old, true); } catch { } // نسخة قديمة لسا شغّالة
        return exe;
    }

    static void Extract(string resource, string path)
    {
        using var from = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!;
        using var to = File.Create(path);
        from.CopyTo(to);
    }

    static string Quote(string arg) => "\"" + arg.TrimEnd('\\').Replace("\"", "\\\"") + "\"";

    static void Error(string text) => MessageBox.Show(text, "مترجم الشاشة", MessageBoxButtons.OK, MessageBoxIcon.Error,
        MessageBoxDefaultButton.Button1, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
}
