using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;

namespace EnCn.LiveTranslator.App;

internal static class ScreenTextCapture
{
    [DllImport("d3d11.dll",ExactSpelling=true)]
    private static extern int D3D11CreateDevice(nint adapter,int driver,nint software,uint flags,
        nint levels,uint levelCount,uint sdk,out nint device,out int level,out nint context);

    [DllImport("d3d11.dll",ExactSpelling=true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi,out nint result);

    internal static IDirect3DDevice Device()
    {
        nint native=0,context=0,dxgi=0,inspectable=0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0,1,0,32,0,0,7,out native,out _,out context));
            var iid=new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
#if NET10_0_OR_GREATER
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native,in iid,out dxgi));
#else
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native,ref iid,out dxgi));
#endif
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi,out inspectable));
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable)!;
        }
        finally
        {
            foreach(var ptr in new[]{inspectable,dxgi,context,native})
                if(ptr!=0)Marshal.Release(ptr);
        }
    }

    public static async Task RunAsync(GraphicsCaptureItem item,ScreenTextReader reader,
        ScreenTextSession session,CancellationToken token,UnityCaptionIndex? index=null)
    {
        using var device=Device();
        const DirectXPixelFormat format=DirectXPixelFormat.B8G8R8A8UIntNormalized;
        var size=item.Size;
        static void Check(int w,int h)
        {
            if(w<=0 || h<=0 || w*(long)h>16777216)throw new NotSupportedException();
        }
        Check(size.Width,size.Height);
        using var pool=Direct3D11CaptureFramePool.CreateFreeThreaded(device,format,2,size);
        using var capture=pool.CreateCaptureSession(item);
        using var closed=CancellationTokenSource.CreateLinkedTokenSource(token);
        object gate=new();
        Direct3D11CaptureFrame? latest=null;
        bool finished=false;
        void Frame(Direct3D11CaptureFramePool sender,object _)
        {
            lock(gate)
            {
                if(finished)return;
                try
                {
                    var nextFrame=sender.TryGetNextFrame();
                    if(nextFrame==null)return;
                    latest?.Dispose();
                    latest=nextFrame;
                }
                catch(Exception){latest=null;closed.Cancel();}
            }
        }
        void Closed(GraphicsCaptureItem sender,object _){lock(gate){if(!finished)closed.Cancel();}}
        item.Closed+=Closed;
        pool.FrameArrived+=Frame;
        try
        {
            capture.StartCapture();
            string last="";
            while(true)
            {
                await Task.Delay(420,closed.Token);
                Direct3D11CaptureFrame? frame;
                lock(gate){frame=latest;latest=null;}
                if(frame!=null)
                {
                    var next=frame.ContentSize;
                    bool resized=next.Width!=size.Width || next.Height!=size.Height;
                    using(frame)
                    {
                        if(!resized)
                        {
                            using var image=await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface,BitmapAlphaMode.Ignore);
                            last=await Task.Run(()=>reader.ReadAsync(image,closed.Token),closed.Token);
                        }
                    }
                    if(resized)
                    {
                        last="";
                        if(next.Width>0 && next.Height>0)
                        {
                            Check(next.Width,next.Height);
                            lock(gate){latest?.Dispose();latest=null;}
                            pool.Recreate(device,format,2,next);
                            size=next;
                        }
                    }
                }
                closed.Token.ThrowIfCancellationRequested();
                session.Observe(index?.Resolve(last)??last);
            }
        }
        catch(OperationCanceledException) when(closed.IsCancellationRequested){}
        finally
        {
            lock(gate){finished=true;latest?.Dispose();latest=null;}
            pool.FrameArrived-=Frame;
            item.Closed-=Closed;
        }
    }
}
