namespace ArabicScreenTranslator;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest")
        {
            ApplicationConfiguration.Initialize();
            SelfTest.Run(args.Length > 1 && !args[1].StartsWith("--") ? args[1]
                : Path.Combine(Path.GetTempPath(), "ast-selftest"), args);
            return;
        }
        using var mutex = new Mutex(true, "ArabicScreenTranslator.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("البرنامج شغّال من قبل. تلقاه في شريط المهام جنب الساعة.", "مترجم الشاشة",
                MessageBoxButtons.OK, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
