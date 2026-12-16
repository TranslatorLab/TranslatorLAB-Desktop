using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private static readonly (string Tag,string Label)[] UiLanguages=UiPacks.Choices;

    private static readonly Dictionary<string,(string Next,string Check)> Welcome=new()
    {
        ["ar"]=("متابعة","التحقق من التحديثات عند بدء التشغيل"),
        ["bn"]=("এগিয়ে যান","শুরুতে স্বয়ংক্রিয় আপডেট পরীক্ষা"),
        ["bo"]=("མུ་མཐུད།","འགོ་འཛུགས་དུས་རང་འགུལ་གྱིས་གསར་སྒྱུར་བརྟག"),
        ["cs"]=("Pokračovat","Při spuštění hledat aktualizace"),
        ["de"]=("Weiter","Beim Start nach Updates suchen"),
        ["es"]=("Continuar","Buscar actualizaciones al iniciar"),
        ["fa"]=("ادامه","بررسی خودکار به‌روزرسانی هنگام اجرا"),
        ["fr"]=("Continuer","Rechercher les mises à jour au démarrage"),
        ["gu"]=("આગળ વધો","શરૂઆતમાં અપડેટ આપમેળે તપાસો"),
        ["he"]=("המשך","בדיקת עדכונים בהפעלה"),
        ["hi"]=("आगे बढ़ें","शुरू होने पर अपडेट स्वतः जाँचें"),
        ["id"]=("Lanjutkan","Periksa pembaruan otomatis saat aplikasi dibuka"),
        ["it"]=("Continua","Cerca aggiornamenti all’avvio"),
        ["ja"]=("続行","起動時に更新を自動確認"),
        ["kk"]=("Жалғастыру","Іске қосылғанда жаңартуды автоматты тексеру"),
        ["km"]=("បន្ត","ពិនិត្យបច្ចុប្បន្នភាពស្វ័យប្រវត្តិពេលបើក"),
        ["ko"]=("계속","시작할 때 자동으로 업데이트 확인"),
        ["mn"]=("Үргэлжлүүлэх","Эхлэхэд шинэчлэлт автоматаар шалгах"),
        ["mr"]=("पुढे जा","सुरू करताना अपडेट आपोआप तपासा"),
        ["ms"]=("Teruskan","Semak kemas kini secara automatik semasa mula"),
        ["my"]=("ဆက်လုပ်ရန်","ဖွင့်ချိန်တွင် အပ်ဒိတ် အလိုအလျောက်စစ်ရန်"),
        ["nl"]=("Doorgaan","Bij opstarten op updates controleren"),
        ["pl"]=("Dalej","Sprawdzaj aktualizacje przy uruchomieniu"),
        ["pt"]=("Continuar","Buscar atualizações ao iniciar"),
        ["ru"]=("Продолжить","Проверять обновления при запуске"),
        ["ta"]=("தொடர்க","தொடக்கத்தில் தானாகப் புதுப்பிப்புகளைச் சரிபார்"),
        ["te"]=("కొనసాగించు","ప్రారంభంలో నవీకరణలు స్వయంగా తనిఖీ చేయి"),
        ["th"]=("ดำเนินการต่อ","ตรวจหาการอัปเดตอัตโนมัติเมื่อเปิดแอป"),
        ["tl"]=("Magpatuloy","Awtomatikong tingnan ang mga update sa pagbukas"),
        ["tr"]=("Devam","Açılışta güncellemeleri denetle"),
        ["ug"]=("داۋاملاشتۇرۇش","قوزغالغاندا يېڭىلانمىنى ئاپتوماتىك تەكشۈرۈش"),
        ["uk"]=("Продовжити","Перевіряти оновлення під час запуску"),
        ["ur"]=("جاری رکھیں","آغاز پر خودکار اپ ڈیٹ جانچ"),
        ["vi"]=("Tiếp tục","Tự kiểm tra cập nhật khi khởi động"),
        ["yue"]=("繼續","啟動時自動檢查更新"),
    };

    private static string WindowsUiLanguage()
    {
        try {return UiStrings.ResolveLanguage("system",Windows.System.UserProfile.GlobalizationPreferences.Languages);}
        catch {return UiStrings.ResolveLanguage("system",[System.Globalization.CultureInfo.CurrentUICulture.Name]);}
    }

    private (ContentDialog Dialog,RadioButtons Choices,CheckBox Check) LanguagePicker()
    {
        var detected=WindowsUiLanguage();
        var native=UiLanguages.Single(x=>x.Tag==detected).Label;
        var choices=new RadioButtons {MaxColumns=1,HorizontalAlignment=HorizontalAlignment.Stretch};
        foreach(var entry in UiLanguages)
            choices.Items.Add(new RadioButton{Tag=entry.Tag,Content=entry.Tag=="system"?"Auto  ·  Windows  ·  "+native:entry.Label});
        var check=new CheckBox{IsChecked=CheckUpdatesOnStartup.IsChecked};
        var body=new StackPanel{Spacing=16,MinWidth=270};
        body.Children.Add(new ScrollViewer{Content=choices, MaxHeight=Math.Clamp(RootGrid.ActualHeight-320,150,330),
            VerticalScrollBarVisibility=ScrollBarVisibility.Visible,HorizontalScrollMode=ScrollMode.Disabled});
        body.Children.Add(new Border{Height=1,Background=LanguageSummaryTextBlock.Foreground,Opacity=0.22});
        body.Children.Add(check);
        var dialog=new ContentDialog
        {
            XamlRoot=RootGrid.XamlRoot,RequestedTheme=RootGrid.ActualTheme,
            Title="Language  /  界面语言",Content=body,DefaultButton=ContentDialogButton.Primary
        };
        void Localize()
        {
            var tag=(choices.SelectedItem as RadioButton)?.Tag as string;
            var language=tag is null or "system"?detected:tag;
            check.Content=UiStrings.Translate("启动时自动检查更新",language);
            dialog.Title="Language  /  "+UiStrings.Translate("界面语言",language);
            dialog.PrimaryButtonText=UiStrings.Translate("继续",language);
            if(Welcome.TryGetValue(language,out var words))
            {
                dialog.Title="Language  /  "+UiLanguages.Single(x=>x.Tag==language).Label;
                dialog.PrimaryButtonText="↓  "+words.Next;
                check.Content=words.Check;
            }
            dialog.FlowDirection=UiPacks.Rtl(language)?FlowDirection.RightToLeft:FlowDirection.LeftToRight;
            dialog.IsPrimaryButtonEnabled=tag!=null;
        }
        choices.SelectionChanged+=(_,_)=>Localize();
        choices.SelectedIndex=Math.Max(0,Array.FindIndex(UiLanguages,x=>x.Tag==_uiLanguagePreference));
        Localize();
        return (dialog,choices,check);
    }

    private async Task ChooseStartupLanguageAsync()
    {
        var (dialog,choices,check)=LanguagePicker();
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || _closingRequested || _windowClosed)return;
        if(choices.SelectedItem is not RadioButton {Tag:string preference})return;
        CheckUpdatesOnStartup.IsChecked=check.IsChecked;
        await SelectUiLanguageAsync(preference);
    }
}
