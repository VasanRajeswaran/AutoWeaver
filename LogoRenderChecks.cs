using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;

namespace AutoWeaver;

internal static class LogoRenderChecks
{
    internal static async Task RunAsync(string report)
    {
        if (!Services.TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
        File.WriteAllText(report,"Software renderer, simulated RDP motion policy\n");
        void Check(bool ok,string name)
        {
            if(!ok) throw new InvalidOperationException(name);
            File.AppendAllText(report,"PASS "+name+"\n");
        }
        var asset=new BitmapImage();
        asset.BeginInit();
        asset.UriSource=new Uri(Path.Combine(AppContext.BaseDirectory,"Assets","AutoWeaver.png"));
        asset.DecodePixelWidth=256;
        asset.CacheOption=BitmapCacheOption.OnLoad;
        asset.EndInit();
        asset.Freeze();
        var logo=new Image{Source=asset,Width=128,Height=128};
        var root=new Grid { Background=UiTheme.Panel,Children={logo} };
        var host=new Window{Content=root,Width=236,Height=256,ShowActivated=false,ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.Manual,Top=-15000,Left=-15000};
        try
        {
            var remote=LogoAnimation.UseMotion(false,true);
            Check(remote && !LogoAnimation.UseMotion(false,false),"Remote motion when Windows effects are off and reduced motion on local desktop");
            var draw=LogoAnimation.Start(logo,false,false,false,remote);
            host.Show(); host.UpdateLayout();
            var seen=new HashSet<uint>();
            var states=new HashSet<int>();
            var pixels=new uint[asset.PixelWidth*asset.PixelHeight];
            var original=new uint[pixels.Length];
            new FormatConvertedBitmap(asset,PixelFormats.Pbgra32,null,0).CopyPixels(original,asset.PixelWidth*4,0);
            var clock=Stopwatch.StartNew();
            bool captured=false;
            while(!draw.IsCompleted && clock.ElapsedMilliseconds<4000)
            {
                if(logo.Source is WriteableBitmap frame)
                {
                    frame.CopyPixels(pixels,frame.PixelWidth*4,0);
                    int count=0;
                    foreach(var color in pixels)
                    {
                        if(color!=0) count++;
                        if ((color>>24)==255) seen.Add(color & 0x00F8F8F8);
                    }
                    states.Add(count);
                    for(int i=0;i<pixels.Length;i++)
                        if(pixels[i]>>24==255 && pixels[i]!=original[i])throw new Exception("Startup changed the original logo colour.");
                    if(!captured && clock.ElapsedMilliseconds>=1140)
                    {
                        var output=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);
                        output.Render(root);
                        var encoder=new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(output));
                        using var file=File.Create(Path.Combine(AppContext.BaseDirectory,"logo-software.png"));
                        encoder.Save(file);
                        captured=true;
                    }
                }
                await Task.Delay(30);
            }
            Check(seen.Count>0 && states.Count>=8 && captured,$"Standard blue drawing with {states.Count} distinct stroke lengths");
            Check(draw.IsCompleted && logo.Source==asset && logo.Opacity==1,"Original artwork restored");
            var erase=LogoAnimation.Start(logo,false,true,true,remote);
            await Task.Delay(1900);
            Check(!erase.IsCompleted && logo.Source==asset && logo.Opacity==1,"Slow browser startup leaves a visible logo");
            await LogoAnimation.FinishExitAsync(logo,erase,CancellationToken.None);
            Check(erase.IsCompleted && logo.Opacity==0,"Ready browser finishes exit");
            var reduced=LogoAnimation.Start(logo,false,true,true,false);
            Check(logo.Opacity==1,"Static mode does not leave a blank startup screen");
            await LogoAnimation.FinishExitAsync(logo,reduced,CancellationToken.None);
            Check(logo.Opacity==0,"Static exit completes");
            var oldExit=LogoAnimation.Start(logo,false,true,true,remote);
            var fallback=LogoAnimation.Start(logo,false,false,false,remote,timerOnly:true);
            var firstSurface=logo.Source as WriteableBitmap;
            await Task.Delay(460);
            firstSurface!.CopyPixels(pixels,firstSurface.PixelWidth*4,0);
            var tip=pixels.Count(pixel=>pixel!=0);
            await Task.Delay(310);
            firstSurface.CopyPixels(pixels,firstSurface.PixelWidth*4,0);
            Check(tip>0 && pixels.Count(pixel=>pixel!=0)>tip,"Stroke advances without composition frame callbacks");
            // Reparent as Studio does when inserting a hidden WebView2 into the browser host.
            root.Children.Remove(logo);
            var nested=new Grid();
            root.Children.Add(nested);
            nested.Children.Add(logo);
            await Task.Delay(130);
            Check(!fallback.IsCompleted && logo.Source==firstSurface,"Reparenting does not end a drawing");
            await fallback.WaitAsync(TimeSpan.FromSeconds(3));
            await LogoAnimation.FinishExitAsync(logo,oldExit,CancellationToken.None);
            Check(logo.Source==asset && logo.Opacity==1,"Late browser completion cannot hide an already finished redraw");
            var staticExit=LogoAnimation.Start(logo,false,true,true,false);
            await LogoAnimation.Start(logo,false,false,false,false);
            await LogoAnimation.FinishExitAsync(logo,staticExit,CancellationToken.None);
            Check(logo.Opacity==1,"Late completion cannot hide a newer static placeholder");
            var interrupted=LogoAnimation.Start(logo,false,true,true,remote,timerOnly:true);
            using(var stop=new CancellationTokenSource())
            {
                stop.Cancel();
                try { await LogoAnimation.FinishExitAsync(logo,interrupted,stop.Token); throw new Exception("Cancellation ignored"); }
                catch(OperationCanceledException) when(stop.IsCancellationRequested) {}
            }
            Check(interrupted.IsCompleted && logo.Source==asset && logo.Opacity==1,"Cancellation restores the visible original");
            var stalled=LogoAnimation.Start(logo,false,true,true,remote,timerOnly:true);
            await Task.Delay(1820);
            var ready=Stopwatch.StartNew();
            await LogoAnimation.FinishExitAsync(logo,stalled,CancellationToken.None);
            Check(logo.Opacity==0 && ready.ElapsedMilliseconds<1500,"Slow startup exits using the timer alone");
            var bench=new LogoAnimation.PaintMap(asset);
            // Check the actual rendered pixels, independent of frame scheduling on RDP.
            foreach(var rainbow in new[]{false,true})
            {
                uint[] palette=[0xFF2046,0xFF7700,0xFFE900,0x00EE65,0x009BFF,0x5242FF,0xC520FF];
                var remaining=palette.ToHashSet();
                for(int i=0;i<=100 && remaining.Count>0;i++)
                {
                    var t=i/100d;
                    bench.Paint(t,1.04*LogoAnimation.Smooth((t-.4)/.6),true,rainbow);
                    bench.Surface.CopyPixels(pixels,asset.PixelWidth*4,0);
                    if(!rainbow)
                    {
                        for(int j=0;j<pixels.Length;j++)if(pixels[j]>>24==255 && pixels[j]!=original[j])
                            throw new InvalidOperationException("Opening a browser outside a workflow tinted the logo.");
                        continue;
                    }
                    remaining.RemoveWhere(stop=>pixels.Any(p=>p>>24==255 &&
                        Math.Abs((int)((p>>16)&255)-(int)(stop>>16))<=12 &&
                        Math.Abs((int)((p>>8)&255)-(int)((stop>>8)&255))<=12 &&
                        Math.Abs((int)(p&255)-(int)(stop&255))<=12));
                }
                if(rainbow)Check(remaining.Count==0,"All seven rainbow colours visible during workflow launch");
                else Check(true,"Standard blue preserved on ordinary browser open");
            }
            var sw=Stopwatch.StartNew();
            var initial=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<600;i++)bench.Paint((i%120)/120d,-1,false);
            var bytes=GC.GetAllocatedBytesForCurrentThread()-initial;
            sw.Stop();
            File.AppendAllText(report,$"METRIC 600 software bitmap updates in {sw.Elapsed.TotalMilliseconds:F1} ms, {bytes/600} managed bytes per update (UI thread)\n");
            var stale=LogoAnimation.Start(logo,false,true,true,remote);
            var replay=LogoAnimation.Start(logo,false,false,false,remote);
            await LogoAnimation.FinishExitAsync(logo,stale,CancellationToken.None);
            Check(!replay.IsCompleted && logo.Opacity==1,"Superseded exit cannot hide a new drawing");
            host.Close();
            await replay.WaitAsync(TimeSpan.FromSeconds(3));
            Check(logo.Source==asset,"Unloading releases the timer and frame buffer");
            await MainWindow.CheckStudioLogoAsync(Check);
            SavePreview(asset,Path.Combine(AppContext.BaseDirectory,"logo-preview.html"));
            File.AppendAllText(report,"ALL PASSED\n");
        }
        finally { if(host.IsLoaded) host.Close(); }
    }
    // Render deterministic frames for the isolated design check. No capture of the user's screen.
    private static void SavePreview(BitmapSource art,string destination)
    {
        if (!Services.TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        var map=new LogoAnimation.PaintMap(art);
        using var output=new System.IO.StreamWriter(destination);
        output.WriteLine("""
            <!doctype html><meta charset="utf-8"><title>AutoWeaver · Studio Logo</title>
            <style>body{background:#121318;color:#e7e9ef;font:14px 'Segoe UI',sans-serif;margin:0;display:grid;place-content:center;min-height:100vh;text-align:center}canvas{width:160px;height:160px;margin:auto}button{background:#1D304A;color:#B8DAFF;border:1px solid #324F74;border-radius:7px;padding:8px 16px;margin:22px 0;cursor:pointer}</style>
            <canvas width="256" height="256" aria-label="Studio logo animation"></canvas><button>Replay</button>
            <script>const frames=[
            """);
        for(int frame=0;frame<=216;frame++)
        {
            bool exit=frame>120;
            double t=exit?(frame-120)/96d:frame/120d;
            map.Paint(t,exit?1.04*LogoAnimation.Smooth((t-.4)/.6):-1,exit,rainbow:exit);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(map.Surface));
            using var bytes=new System.IO.MemoryStream();
            encoder.Save(bytes);
            output.WriteLine("'data:image/png;base64,"+Convert.ToBase64String(bytes.ToArray())+"',");
        }
        output.WriteLine("""
            ].map(src=>{const im=new Image();im.src=src;return im});
            const ctx=document.querySelector('canvas').getContext('2d');let id;
            function play(){cancelAnimationFrame(id);const start=performance.now();
            function draw(now){const ms=Math.max(0,now-start),n=Math.min(216,Math.round((ms<=2000?ms:Math.max(2000,ms-850))*.06));
            const pad=n>120?0:7.68*(1-n/120)**4;
            ctx.clearRect(0,0,256,256);ctx.drawImage(frames[n],pad,pad,256-2*pad,256-2*pad);
            if(n<216)id=requestAnimationFrame(draw);else id=requestAnimationFrame(()=>ctx.drawImage(frames[120],0,0,256,256))}
            id=requestAnimationFrame(draw)}
            document.querySelector('button').onclick=play;Promise.all(frames.map(f=>f.decode())).then(play)</script>
            """);
    }

}

public partial class MainWindow
{
    internal static async Task CheckStudioLogoAsync(Action<bool,string> check)
    {
        if(!Services.TestIsolation.Active) throw new InvalidOperationException("Isolation required");
        var window=new MainWindow { RunSelfTestOnLoad=true, UiPreviewMode=true, LazyBrowserForChecks=true,
            ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-20000, Top=-20000, Width=1200, Height=740 };
        try
        {
            window.Show();
            for(int i=0; i<400 && !window._ready; i++) await Task.Delay(50);
            check(window._ready && window.BrowserHost.Child==window.BrowserPlaceholder,"Studio starts on its placeholder in software mode");
            var logo=window.PlaceholderLogo;
            window.UpdateLayout();
            var center=logo.TranslatePoint(new Point(64,64),window.BrowserHost);
            var acquire=window.StudioLeaseAsync("workflow run");
            bool covered=false;
            int frames=0;
            var samples=new HashSet<uint>();
            uint[] pixels=new uint[256*256];
            var clock=Stopwatch.StartNew();
            while(!acquire.IsCompleted && clock.ElapsedMilliseconds<20000)
            {
                await Task.Delay(30);
                if(window._studioBrowser is not { Visibility:Visibility.Hidden } || !logo.IsVisible || logo.Opacity==0) continue;
                covered=true;
                var now=logo.TranslatePoint(new Point(64,64),window.BrowserHost);
                if((now-center).Length>1) throw new InvalidOperationException("The startup message moved the logo.");
                if(logo.Source is WriteableBitmap bitmap)
                {
                    bitmap.CopyPixels(pixels,bitmap.PixelWidth*4,0);
                    var ink=Array.Find(pixels,p=>(p>>24)==255);
                    if(ink!=0) samples.Add(ink);
                    frames++;
                }
            }
            using(await acquire.WaitAsync(TimeSpan.FromSeconds(3)))
            {
                check(covered && window.BrowserHost.Child==window.Browser && window.Browser.IsVisible,
                    "Studio holds its logo at a fixed position until WebView2 is ready");
                if(LogoAnimation.UseMotion(SystemParameters.ClientAreaAnimation,SystemParameters.IsRemoteSession))
                    check(frames>=3 && samples.Count>=2,$"Studio workflow launch captured {samples.Count} distinct colours in {frames} software frame samples");
            }
            var release=window.StudioLifecycle.ReleaseIfUnusedAsync("logo check",immediately:true,evenIfKeptRunning:true);
            await release.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(2300);
            check(window.BrowserHost.Child==window.BrowserPlaceholder && logo.Source is BitmapSource and not WriteableBitmap &&
                logo.Opacity==1 && logo.IsVisible && window.StudioLifecycle.Stops==1,"Studio redraws the original logo after real browser release");
        }
        finally { window.Close(); }
    }
}
