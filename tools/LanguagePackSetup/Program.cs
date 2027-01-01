// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("TranslatorLAB Language Pack")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace TranslatorLab.LanguagePackSetup
{
    internal sealed class SetupForm : Form
    {
        private readonly string source = AppDomain.CurrentDomain.BaseDirectory;
        private readonly Label heading, description, help;
        private readonly Button browse, install, cancel;
        private readonly TextBox location;
        private readonly ComboBox language;
        private string selection;
        private bool busy, complete, already;
        private int loadError;
        private PackInfo info;
        private string[] words;

        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var form = new SetupForm()) Application.Run(form);
        }

        private static string NativeName(string code)
        {
            switch(code)
            {
                case "tl": return "Filipino";
                case "yue": return "粵語";
                case "zh-TW": return "繁體中文";
                case "zh-CN": return "简体中文";
            }
            try { return CultureInfo.GetCultureInfo(code).NativeName; }
            catch (CultureNotFoundException) { return code; }
        }

        private sealed class Option(string code)
        {
            internal string Code => code;
            public override string ToString() => NativeName(code);
        }

        internal SetupForm()
        {
            Text = "TranslatorLAB";
            Font = new Font("Segoe UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            AutoScaleDimensions = new SizeF(96,96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(636,454);
            MinimumSize = new Size(510,390);
            AllowDrop = true;
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, Height = 70, Padding = new Padding(12,9,12,9) };
            var page = new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=1, AutoScroll=true,
                Padding = new Padding(22,15,22,8), GrowStyle=TableLayoutPanelGrowStyle.AddRows };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            Controls.Add(page);
            Controls.Add(bar);
            var head = new TableLayoutPanel { ColumnCount=2, AutoSize=true, Dock=DockStyle.Top };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            heading = Caption();
            heading.Font = new Font(Font.FontFamily, 14,FontStyle.Bold);
            head.Controls.Add(heading);
            language = new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,Width=182,DropDownWidth=250};
            language.AccessibleName="Language";
            foreach(var code in SetupText.All.Keys) language.Items.Add(new Option(code));
            head.Controls.Add(language);
            page.Controls.Add(head);
            description = Caption();
            page.Controls.Add(description);
            location = new TextBox { Dock=DockStyle.Top, ReadOnly=true,BackColor=Color.WhiteSmoke,TabStop=false,
                Margin=new Padding(3,10,3,8), RightToLeft=RightToLeft.No };
            page.Controls.Add(location);
            browse = ActionButton(200);
            browse.Enabled = false;
            browse.Click += (s,e) => Pick();
            page.Controls.Add(browse);
            help = Caption();
            help.ForeColor = Color.FromArgb(60,77,96);
            page.Controls.Add(help);
            cancel = ActionButton(110);
            cancel.Click += (s,e) => Close();
            bar.Controls.Add(cancel);
            CancelButton=cancel;
            install = ActionButton(157);
            install.BackColor = Color.FromArgb(0,92,155);
            install.ForeColor = Color.White;
            install.FlatStyle = FlatStyle.Flat;
            install.FlatAppearance.BorderSize = 0;
            install.Enabled = false;
            bar.Controls.Add(install);
            install.Click += async (s,e) => await Apply();
            language.SelectedIndexChanged += (s,e) => Render();
            Choose(CultureInfo.CurrentUICulture.Name);
            Shown += async (s,e) => await Init();
            FormClosing += (s,e) => e.Cancel = busy;
            DragEnter += (s,e) => e.Effect = browse.Enabled && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
            DragDrop += (s,e) => {
                if (browse.Enabled && e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length==1)
                    SelectTarget(paths[0]);
            };
        }

        private static Label Caption() => new Label { AutoSize=true, Dock=DockStyle.Top, UseMnemonic=false,
            Margin=new Padding(3,7,3,7) };
        private static Button ActionButton(int width) => new Button {AutoSize=true, MinimumSize=new Size(width,39),
            Anchor=AnchorStyles.Left, UseVisualStyleBackColor=true, Padding=new Padding(9,3,9,3)};

        private void Choose(string code)
        {
            var target = SetupText.For(code)[0];
            language.SelectedItem = language.Items.Cast<Option>().First(x=>x.Code == target);
        }

        private void Render()
        {
            if (!(language.SelectedItem is Option item)) return;
            words = SetupText.For(item.Code);
            Text = words[1] + "  ·  TranslatorLAB";
            var rtl = new[]{"ar","fa","he","ug","ur"}.Contains(item.Code);
            heading.RightToLeft = description.RightToLeft = help.RightToLeft = rtl ? RightToLeft.Yes : RightToLeft.No;
            heading.Text = info == null ? words[1] : complete ? words[already?13:12]
                : NativeName(info.Target) + "   ·   " + info.Count.ToString("N0");
            browse.Text = words[2] + "…";
            cancel.Text = words[complete?5:loadError!=0?6:4];
            install.Text = words[busy?22:3];
            description.Text = complete ? words[9] : loadError!=0 ? words[loadError]
                : info == null ? "…" : words[7] + "\n" + words[8];
            help.Text = complete ? words[14] : loadError!=0 ? words[7]
                : words[11] + "\n" + words[10];
            browse.Visible = install.Visible = !complete && loadError==0;
        }

        private static int ErrorCode(Exception error, int fallback) =>
            error.Data["SetupText"] is int code ? code : fallback;

        private async Task Init()
        {
            try
            {
                var pack = await Task.Run(() => PackInstaller.Read(source));
                if (IsDisposed) return;
                info = pack;
                Choose(info.Target);
                location.Text = info.GameExe ?? "";
                browse.Enabled = true;
                browse.Focus();
            }
            catch (Exception error)
            {
                if (IsDisposed) return;
                loadError = ErrorCode(error,15);
                location.Visible = false;
            }
            Render();
        }

        private void Pick()
        {
            using (var dialog = new OpenFileDialog {
                Title = words[2], Filter = "EXE (*.exe)|*.exe",
                FileName = info.GameExe ?? "", RestoreDirectory = true, CheckFileExists = true })
                if (dialog.ShowDialog(this) == DialogResult.OK) SelectTarget(dialog.FileName);
        }

        private void SelectTarget(string path)
        {
            selection=null;
            install.Enabled=false;
            location.Text="";
            try
            {
                var root=PackInstaller.ResolveGame(path);
                location.Text=Path.Combine(root,"game");
                location.SelectionStart=location.TextLength;
                location.ScrollToCaret();
                selection=path;
                install.Enabled=true;
                install.Focus();
            }
            catch (Exception error) { Warning(error); }
        }

        private void Warning(Exception error)
        {
            var code = ErrorCode(error,21);
            var detail = error.Data["File"] as string;
            MessageBox.Show(this,words[code] + (string.IsNullOrEmpty(detail) ? "" : "\n\n"+detail),
                words[1],MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }

        private async Task Apply()
        {
            if (selection == null || busy || complete) return;
            busy = true;
            browse.Enabled = install.Enabled = cancel.Enabled = false;
            Render();
            try
            {
                already = await Task.Run(() => PackInstaller.Install(source,selection)) == 0;
                complete = true;
            }
            catch(Exception error) { Warning(error); }
            finally
            {
                busy=false;
                browse.Enabled = install.Enabled = !complete;
                cancel.Enabled = true;
                Render();
                if (complete) cancel.Focus();
            }
        }
    }
}
