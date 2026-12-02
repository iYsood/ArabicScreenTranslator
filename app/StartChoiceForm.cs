namespace ArabicScreenTranslator;

enum StartChoice { None, Full, Region, Last }

/// <summary>أول ما يفتح البرنامج: وش تبي تترجم؟ وبعدها تشتغل الترجمة المباشرة لحالها.</summary>
sealed class StartChoiceForm : Form
{
    public StartChoice Choice { get; private set; }

    public StartChoiceForm(bool hasLast)
    {
        Text = "مترجم الشاشة";
        RightToLeft = RightToLeft.Yes;
        RightToLeftLayout = true;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(238, 240, 246);
        Font = new Font("Segoe UI", 10f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ShowInTaskbar = true;

        var root = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(22, 18, 22, 18),
        };
        Controls.Add(root);
        root.Controls.Add(new Label
        {
            Text = "وش تبي تترجم؟", AutoSize = true, Font = new Font("Segoe UI", 16f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4),
        });
        root.Controls.Add(new Label
        {
            Text = "الترجمة تشتغل مباشرة وتتحدث لحالها كل ما تغيّر النص.", AutoSize = true,
            ForeColor = Color.FromArgb(138, 146, 168), Margin = new Padding(0, 0, 0, 14),
        });

        Button Big(string title, string sub, StartChoice c, Color color)
        {
            var b = new Button
            {
                Text = $"{title}\n{sub}", Width = 340, Height = 64, FlatStyle = FlatStyle.Flat, BackColor = color,
                ForeColor = Color.White, TextAlign = ContentAlignment.MiddleRight, Padding = new Padding(10, 0, 10, 0),
                Margin = new Padding(0, 0, 0, 10), Cursor = Cursors.Hand,
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += (_, _) => { Choice = c; DialogResult = DialogResult.OK; };
            return b;
        }

        root.Controls.Add(Big("الشاشة كاملة", "يترجم كل النص الإنجليزي بالشاشة اللي فيها الماوس", StartChoice.Full,
            Color.FromArgb(37, 99, 235)));
        root.Controls.Add(Big("تحديد منطقة", "حدد المكان بالماوس، مثل ترجمة فيلم أو لعبة", StartChoice.Region,
            Color.FromArgb(28, 32, 48)));
        if (hasLast)
            root.Controls.Add(Big("آخر منطقة حددتها", "نفس المكان اللي اخترته المرة اللي فاتت", StartChoice.Last,
                Color.FromArgb(28, 32, 48)));
        root.Controls.Add(new Label
        {
            Text = "إيقاف وتشغيل: Ctrl+Alt+L  •  اللوحة: Ctrl+Alt+O", AutoSize = true,
            ForeColor = Color.FromArgb(138, 146, 168), Margin = new Padding(0, 4, 0, 0),
        });
    }
}
