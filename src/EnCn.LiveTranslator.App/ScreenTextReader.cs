using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace EnCn.LiveTranslator.App;

internal readonly record struct ScreenRegion(int Left,int Top,int Right,int Bottom)
{
    public (int X,int Y,int Width,int Height) Bounds(int width,int height)
    {
        if(Left<0||Top<0||Right>100||Bottom>100||Right<=Left||Bottom<=Top||
           width is <1 or >16384||height is <1 or >16384)
            throw new ArgumentOutOfRangeException(nameof(width));
        int x=width*Left/100,y=height*Top/100;
        return (x,y,Math.Max(1,width*Right/100-x),Math.Max(1,height*Bottom/100-y));
    }
}

internal sealed class ScreenTextReader(OcrEngine engine, ScreenRegion region)
{
    private byte[] pixels=[],crop=[];
    // Windows OCR inserts spaces between adjacent CJK glyphs. Preserve real
    // Latin word boundaries, punctuation and separate UI lines.
    internal static string NormalizeLine(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text.Trim(),
            @"(?<=[\u3400-\u9fff\u3040-\u30ff]) +(?=[\u3400-\u9fff\u3040-\u30ff])","");
    public async Task<string> ReadAsync(SoftwareBitmap image,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int width=image.PixelWidth,height=image.PixelHeight;
        var (x,y,w,h)=region.Bounds(width,height);
        if(image.BitmapPixelFormat!=BitmapPixelFormat.Bgra8 || width*(long)height>16777216 ||
           w>OcrEngine.MaxImageDimension || h>OcrEngine.MaxImageDimension)
            throw new NotSupportedException();
        if(pixels.Length!=width*height*4)pixels=new byte[width*height*4];
        if(crop.Length!=w*h*4)crop=new byte[w*h*4];
        try
        {
            image.CopyToBuffer(pixels.AsBuffer());
            for(int i=0;i<h;i++)
                Buffer.BlockCopy(pixels,((y+i)*width+x)*4,crop,i*w*4,w*4);
            using var bitmap=SoftwareBitmap.CreateCopyFromBuffer(crop.AsBuffer(),BitmapPixelFormat.Bgra8,w,h,BitmapAlphaMode.Ignore);
            var result=await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
            return string.Join("\n",result.Lines.Select(line=>NormalizeLine(line.Text)).Where(t=>t.Length>0));
        }
        finally { Array.Clear(pixels); Array.Clear(crop); }
    }
}

// Each session owns its text. A late translation may only update the same
// stable frame, including when a previous line reappears after a scene change.
internal sealed class ScreenTextSession(Func<string,CancellationToken,Task<string>> translate,
    Action<string,string> show) : IAsyncDisposable
{
    private readonly CancellationTokenSource stop=new();
    private Task? pending;
    private string current="";
    private bool submitted;
    private int revision;
    private readonly Dictionary<string,string> cache=new();
    public void Observe(string text)
    {
        if(stop.IsCancellationRequested)return;
        if(text.Length>1600 || !text.Any(char.IsLetter))text="";
        if(current!=text)
        {
            revision++;
            current=text;
            submitted=false;
            show(text,"");
            return;
        }
        if(submitted || text.Length==0 || pending is {IsCompleted:false})return;
        submitted=true;
        if(cache.TryGetValue(text,out var translated)){show(text,translated);return;}
        pending=Run(text,revision);
    }
    private async Task Run(string text,int id)
    {
        try
        {
            var result=await translate(text,stop.Token);
            if(stop.IsCancellationRequested)return;
            if(cache.Count>=128)cache.Clear();
            cache[text]=result;
            if(revision==id)show(text,result);
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) {}
        catch(Exception) {if(!stop.IsCancellationRequested && revision==id)show(text,"⚠ HY-MT2");}
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if(pending!=null)await pending;
        cache.Clear();
        current="";
        stop.Dispose();
    }
}
