using Windows.Graphics.Capture;
using Windows.Media.Ocr;
using System.Globalization;

namespace EnCn.LiveTranslator.App;

internal sealed class Program : Form
{
    private readonly CaptionLookup table;
    private readonly Button start=new(){AutoSize=true,Height=34};
    private readonly ComboBox language=new(){Width=170,DropDownStyle=ComboBoxStyle.DropDownList};
    private readonly ComboBox region=new(){Width=165,DropDownStyle=ComboBoxStyle.DropDownList};
    private readonly Label label=new(){Dock=DockStyle.Fill,AutoEllipsis=true,UseMnemonic=false,
        Font=new Font("Segoe UI",16),Padding=new Padding(14),ForeColor=Color.White};
    private readonly Windows.Globalization.Language[] languages=OcrEngine.AvailableRecognizerLanguages.ToArray();
    private CancellationTokenSource? running;
    private static readonly bool Chinese=CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="zh";
    private static string T(string zh,string en)=>Chinese?zh:en;
    private static CaptionLookup LoadTable()
    {
        var file=new FileInfo(Path.Combine(AppContext.BaseDirectory,CaptionLookup.FileName));
        if(!file.Exists || file.Length is <=0 or >67108864 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        using var input=file.OpenRead();
        return new CaptionLookup(input);
    }
    [STAThread]
    private static int Main(string[] args)
    {
        if(args is ["--verify"])
        {
            try { return LoadTable().Count>0?0:1; }catch{return 2;}
        }
        ApplicationConfiguration.Initialize();
        try{Application.Run(new Program(LoadTable()));return 0;}
        catch{MessageBox.Show(T("无法打开字幕包。请检查字幕表和 Windows OCR。","Check the caption table and Windows OCR."),"TranslatorLAB");return 1;}
    }

    private Program(CaptionLookup data)
    {
        table=data;
        Text=$"TranslatorLAB   ·   {table.Source} → {table.Target}   ·   {table.Count:N0}";
        TopMost=true;
        BackColor=Color.FromArgb(25,29,37);
        Font=new Font("Segoe UI",10);
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize=new Size(760,215);
        MinimumSize=new Size(610,190);
        var bar=new FlowLayoutPanel{Dock=DockStyle.Top,AutoSize=true,Padding=new Padding(10),BackColor=Color.FromArgb(46,52,65)};
        language.Items.AddRange(languages.Select(x=>(object)x.NativeName).ToArray());
        if(languages.Length>0)
        {
            int exact=Array.FindIndex(languages,l=>l.LanguageTag.Equals(table.Source,StringComparison.OrdinalIgnoreCase));
            language.SelectedIndex=exact>=0?exact:Math.Max(0,Array.FindIndex(languages,l=>
                l.LanguageTag.Split('-')[0].Equals(table.Source.Split('-')[0],StringComparison.OrdinalIgnoreCase)));
        }
        region.Items.AddRange(new object[]{T("下方 40%","Bottom 40%"),T("下方 60%","Bottom 60%"),T("整个窗口","Full window"),T("上方 40%","Top 40%")});
        region.SelectedIndex=0;
        start.Text=T("选择游戏窗口","Choose game window");
        start.UseVisualStyleBackColor=true;
        start.Enabled=languages.Length>0 && GraphicsCaptureSession.IsSupported();
        label.Text=start.Enabled?T("请只选择游戏窗口。字幕在本机识别，未匹配时保留原文。","Choose only the game window. OCR runs locally. Unmatched lines stay in the original language."):
            T("请检查 Windows 窗口捕获支持及 OCR 语言组件。","Check Windows capture support and OCR language packs.");
        bar.Controls.AddRange([language,region,start]);
        Controls.Add(label);
        Controls.Add(bar);
        start.Click+=SelectWindow;
        FormClosing+=(_,_)=>running?.Cancel();
    }

    private async void SelectWindow(object? sender,EventArgs e)
    {
        if(running!=null){running.Cancel();return;}
        using var stop=new CancellationTokenSource();
        running=stop;
        start.Enabled=language.Enabled=region.Enabled=false;
        try
        {
            var engine=OcrEngine.TryCreateFromLanguage(languages[language.SelectedIndex])??throw new NotSupportedException();
            var area=region.SelectedIndex switch{
                1=>new ScreenRegion(0,40,100,100),2=>new ScreenRegion(0,0,100,100),
                3=>new ScreenRegion(0,0,100,40),_=>new ScreenRegion(0,60,100,100)};
            var picker=new GraphicsCapturePicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,Handle);
            var item=await picker.PickSingleItemAsync();
            if(item==null || stop.IsCancellationRequested)return;
            start.Text=T("停止字幕","Stop captions");
            start.Enabled=true;
            label.Text="…";
            await using var session=new ScreenTextSession((text,_)=>Task.FromResult(table.Translate(text)),
                (text,value)=>{if(!stop.IsCancellationRequested)label.Text=value.Length==0?text:value;});
            await ScreenTextCapture.RunAsync(item,new ScreenTextReader(engine,area),session,stop.Token);
            if(!IsDisposed)label.Text="";
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch{if(!IsDisposed)label.Text=T("请检查语言组件、窗口及识别区域。","Check the OCR language, game window and region.");}
        finally
        {
            running=null;
            if(!IsDisposed){
                start.Text=T("选择游戏窗口","Choose game window");
                start.Enabled=language.Enabled=region.Enabled=true;
                if(stop.IsCancellationRequested)label.Text="";
            }
        }
    }
}
