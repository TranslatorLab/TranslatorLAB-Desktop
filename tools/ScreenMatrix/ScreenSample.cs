using Windows.Media.Ocr;
using Windows.Graphics.Imaging;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using EnCn.LiveTranslator.App;

internal static class ScreenSample
{
    // No window handle, capture session, model or network. No pixel or text fixtures on disk.
    public static async Task<object> Test(IEnumerable<string> samples,UnityCaptionIndex? catalog=null)
    {
        var rows=samples.Where(t=>t.Length<=56).OrderByDescending(t=>t.Length).Take(catalog==null?3:100).ToArray();
        var reader=new ScreenTextReader(OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
            ?? throw new NotSupportedException(),new ScreenRegion(0,60,100,100));
        using var canvas=new Bitmap(1600,400,PixelFormat.Format32bppArgb);
        using var font=new Font("Arial",29);
        var data=new byte[1600*400*4];
        int exact=0,words=0,nonempty=0,corrected=0,improved=0,worse=0,spacing=0,letterCase=0,punctuation=0;
        static string Words(string value)=>new string(value.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        foreach(string row in rows)
        {
            using(var g=Graphics.FromImage(canvas))
            {
                g.Clear(Color.Black);
                g.DrawString("Excluded header",font,Brushes.White,25,30);
                g.DrawString(row,font,Brushes.White,25,265);
            }
            var bits=canvas.LockBits(new Rectangle(0,0,1600,400),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try {Marshal.Copy(bits.Scan0,data,0,data.Length);}
            finally {canvas.UnlockBits(bits);}
            using var image=SoftwareBitmap.CreateCopyFromBuffer(data.AsBuffer(),BitmapPixelFormat.Bgra8,1600,400,BitmapAlphaMode.Ignore);
            var actual=await reader.ReadAsync(image,default);
            var resolved=catalog?.Resolve(actual)??actual;
            if(resolved==row.Trim())corrected++;
            if(actual!=row.Trim() && resolved==row.Trim())improved++;
            if(resolved!=actual && resolved!=row.Trim())worse++;
            if(resolved!=row.Trim() && Words(resolved)==Words(row))
            {
                if(resolved.Replace(" ","")==row.Replace(" ",""))spacing++;
                else if(resolved.Equals(row.Trim(),StringComparison.OrdinalIgnoreCase))letterCase++;
                else punctuation++;
            }
            if(actual==row.Trim())exact++;
            if(Words(actual)==Words(row))words++;
            if(actual.Length!=0)nonempty++;
        }
        return new{samples=rows.Length,exact,words,nonempty,corrected,improved,worse,spacing,letterCase,punctuation};
    }
}
