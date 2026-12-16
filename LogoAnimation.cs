using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AutoWeaver;

/// <summary>Paint the actual logo, following its W centreline. Every frame is a normal CPU
/// bitmap, including on Remote Desktop. WPF animation clocks are not part of browser startup.</summary>
internal static class LogoAnimation
{
    private static readonly Point[] Pen = [new(40,36), new(86,212), new(128,100), new(170,212), new(216,36)];
    // Seven colour stops in a single moving gradient. Only neighbouring hues span the W at once.
    private static readonly uint[] Ink = [0xFF2046,0xFF7700,0xFFE900,0x00EE65,0x009BFF,0x5242FF,0xC520FF];
    internal static double Smooth(double t)
    {
        t=Math.Clamp(t,0,1);
        return t*t*(3-2*t);
    }
    private static uint Mix(uint a,uint b,int weight)
    {
        // Interpolate two packed RGB pairs with 8 fractional bits per channel.
        const uint rb=0xFF00FF, green=0x00FF00;
        var x=(uint)(256-weight);
        var y=(uint)weight;
        return ((((a&rb)*x+(b&rb)*y)>>8)&rb) | ((((a&green)*x+(b&green)*y)>>8)&green);
    }
    private static readonly DependencyProperty PlaybackProperty = DependencyProperty.RegisterAttached(
        "Playback", typeof(Playback), typeof(LogoAnimation));
    // Retain the identity (only the completion task) after an animation ends. A slow
    // browser can report ready after the placeholder has been drawn again.
    private static readonly DependencyProperty TransitionProperty = DependencyProperty.RegisterAttached(
        "Transition", typeof(Task), typeof(LogoAnimation));
    private static Playback? Current(Image logo) => (Playback?)logo.GetValue(PlaybackProperty);

    // RDP can clear the Windows animation flag even when the user did not turn off motion.
    internal static bool UseMotion(bool windowsMotion, bool remote) => windowsMotion || remote;

    public static void Play(Image logo, bool glow = false) => Start(logo, glow, false, false);
    public static Task EraseAsync(Image logo, bool waitForBrowser = false, bool rainbow=false) =>
        Start(logo, false, true, waitForBrowser, rainbow:rainbow);

    internal static Task Start(Image logo, bool glow, bool erase, bool waitForBrowser, bool? motion = null, bool timerOnly = false, bool rainbow=false)
    {
        Current(logo)?.Finish(hide:false);
        logo.Effect=null;
        logo.OpacityMask=null;
        if (logo.Source is not BitmapSource source || logo.Visibility!=Visibility.Visible ||
            !(motion ?? UseMotion(SystemParameters.ClientAreaAnimation,SystemParameters.IsRemoteSession)))
        {
            // Even with reduced motion keep the original image visible throughout initialization.
            logo.Opacity=erase && !waitForBrowser ? 0 : 1;
            var completed=new TaskCompletionSource();
            completed.SetResult();
            logo.SetValue(TransitionProperty,completed.Task);
            return completed.Task;
        }
        var player=new Playback(logo,source,glow,erase,waitForBrowser,timerOnly,rainbow && erase);
        logo.SetValue(TransitionProperty,player.Done);
        logo.SetValue(PlaybackProperty,player);
        player.Begin();
        return player.Done;
    }

    internal static async Task FinishExitAsync(Image logo, Task animation, CancellationToken ct, TimeSpan? timeout=null)
    {
        bool Superseded() => logo.GetValue(TransitionProperty) is Task current && current!=animation;
        if (Superseded()) return;
        var owner=Current(logo);
        if (ct.IsCancellationRequested)
        {
            owner?.Finish(hide:false);
            ct.ThrowIfCancellationRequested();
        }
        owner?.BrowserReady();
        try { await animation.WaitAsync(timeout ?? TimeSpan.FromSeconds(2),ct); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { owner?.Finish(hide:false); throw; }
        if (Superseded()) return;
        if (owner!=null) owner.Finish(hide:true);
        else if (Current(logo)==null) { logo.OpacityMask=null; logo.Opacity=0; }
    }

    // Project each opaque pixel onto the W once. Blend neighbouring projections at the
    // corners so a pixel never jumps abruptly from one stroke to the next.
    internal sealed class PaintMap
    {
        private readonly record struct Sample(int Index, int Distance, uint Original);
        private readonly Sample[] samples;
        private const int Units=1024;
        private readonly (uint Tint,int Weight,uint Alpha)[] ramp=new (uint,int,uint)[Units+1];
        private readonly uint[] pixels;
        public readonly WriteableBitmap Surface;

        // Geometry and original colours are immutable for a frozen source. Share only
        // these samples, never the mutable bitmap or a reference to the owning window.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource,Sample[]> Cache=new();
        public PaintMap(BitmapSource source)
        {
            int w=source.PixelWidth,h=source.PixelHeight;
            Surface=new WriteableBitmap(w,h,96,96,PixelFormats.Pbgra32,null);
            pixels=new uint[w*h];
            samples=source.IsFrozen ? Cache.GetValue(source,Project) : Project(source);
        }

        private static Sample[] Project(BitmapSource source)
        {
            int w=source.PixelWidth,h=source.PixelHeight;
            var pixels=new uint[w*h];
            var bitmap=new FormatConvertedBitmap(source,PixelFormats.Pbgra32,null,0);
            bitmap.CopyPixels(pixels,w*4,0);
            var samples=new Sample[pixels.Count(p=>(p>>24)!=0)];
            int entry=0;
            double length=0;
            for(int i=1;i<Pen.Length;i++) length+=(Pen[i]-Pen[i-1]).Length;
            for(int index=0;index<pixels.Length;index++)
            {
                if(pixels[index]>>24==0) continue;
                var point=new Point((index%w+.5)*256/w,(index/w+.5)*256/h);
                double prior=0, distance=0, weights=0;
                for(int i=1;i<Pen.Length;i++)
                {
                    var axis=Pen[i]-Pen[i-1];
                    var size=axis.Length;
                    axis/=size;
                    var offset=point-Pen[i-1];
                    var projection=offset*axis;
                    // Include the round end caps. At a joint both legs contribute so the
                    // leading edge stays connected as the drawing changes direction.
                    var along=Math.Clamp(projection,i==1 ? -26 : 0,i==Pen.Length-1 ? size+26 : size);
                    var d=(offset-axis*along).LengthSquared+225;
                    var weight=1/(d*d*d);
                    distance+=(prior+along)*weight;
                    weights+=weight;
                    prior+=size;
                }
                int unit=(int)Math.Clamp((distance/weights+26)*Units/(length+52),0,Units);
                samples[entry++]=new(index,unit,pixels[index]);
            }
            return samples;
        }

        public void Paint(double progress,double wipe,bool erase,bool rainbow=false)
        {
            double front=Smooth(progress)*1.24;
            for(int i=0;i<=Units;i++)
            {
                double distance=i/(double)Units;
                double coverage=erase ? 1-Smooth((wipe-distance)/.038) : Smooth((front-distance)/.038);
                if(!erase || !rainbow)
                {
                    ramp[i]=(0,0,(uint)(coverage*256));
                    continue;
                }
                // The colour lags at the tip. A soft, narrow edge traces the original stroke.
                double phase=(progress-.16)*1.70-distance*.32;
                // Reach violet before blending back to the original blue artwork.
                double inkPosition=Smooth(phase/.86)*(Ink.Length-1);
                int left=Math.Min(Ink.Length-2,(int)inkPosition);
                uint tint=Mix(Ink[left],Ink[left+1],(int)(256*(inkPosition-left)));
                double wash=Smooth((front-distance)/.10)*(1-Smooth((phase-.87)/.18));
                ramp[i]=(tint,(int)(wash*256),(uint)(coverage*256));
            }
            foreach(var p in samples)
            {
                var (tint,weight,alpha)=ramp[p.Distance];
                if(alpha==0) { pixels[p.Index]=0; continue; }
                if(weight==0 && alpha==256) { pixels[p.Index]=p.Original; continue; }
                uint a=p.Original>>24;
                uint color=a==255 ? tint : Mix(0,tint,(int)a);
                uint rgb=Mix(p.Original,color,weight);
                pixels[p.Index]=((a*alpha>>8)<<24) | (alpha==256 ? rgb : Mix(0,rgb,(int)alpha));
            }
            Surface.WritePixels(new Int32Rect(0,0,Surface.PixelWidth,Surface.PixelHeight),pixels,Surface.PixelWidth*4,0);
        }
    }

    private sealed class Playback(Image logo,BitmapSource art,bool glow,bool erase,bool waitForBrowser,bool timerOnly,bool rainbow)
    {
        private readonly TaskCompletionSource completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch clock=new();
        private readonly DispatcherTimer timer=new(DispatcherPriority.Background,logo.Dispatcher) { Interval=TimeSpan.FromMilliseconds(50) };
        private readonly ScaleTransform scale=new();
        private PaintMap? paint;
        private double lastFrame=-100;
        private void Subscribe()
        {
            if(!timerOnly) CompositionTarget.Rendering+=Tick;
            timer.Start(); // Fall back to elapsed time when a remote desktop stops rendering.
        }
        private void Unsubscribe()
        {
            if(!timerOnly) CompositionTarget.Rendering-=Tick;
            timer.Stop();
        }
        private double release=waitForBrowser ? double.PositiveInfinity : 640;
        public Task Done => completion.Task;

        public void Begin()
        {
            if(!logo.IsLoaded) { logo.Loaded+=Loaded; return; }
            StartFrames();
        }

        private void Loaded(object sender,RoutedEventArgs e) => StartFrames();

        private void StartFrames()
        {
            logo.Loaded-=Loaded;
            logo.Unloaded+=Unloaded;
            logo.RenderTransformOrigin=new Point(.5,.5);
            logo.RenderTransform=scale;
            paint=new PaintMap(art);
            clock.Start();
            Frame();
            logo.Source=paint.Surface;
            logo.Opacity=1;
            timer.Tick+=Fallback;
            Subscribe();
        }

        private void Unloaded(object sender,RoutedEventArgs e)
        {
            // The placeholder is reparented into the startup grid. A queued Unloaded
            // notification from the previous parent must not end a new transition.
            _ = logo.Dispatcher.InvokeAsync(() => {
                if (!logo.IsLoaded) Finish(hide:false);
            },DispatcherPriority.Loaded);
        }

        public void BrowserReady()
        {
            release=Math.Max(640,clock.Elapsed.TotalMilliseconds);
            if(paint!=null && !timer.IsEnabled)
            {
                paint.Paint(1,-1,true);
                logo.Source=paint.Surface;
                Subscribe();
            }
        }
        private void Tick(object? sender,EventArgs e) => Frame();
        private void Fallback(object? sender,EventArgs e)
        {
            // Avoid an extra bitmap upload between normal composition frames. If RDP
            // suspends the compositor the dispatcher still advances the animation.
            if (clock.Elapsed.TotalMilliseconds-lastFrame>=32) Frame();
        }
        private void Frame()
        {
            double ms=clock.Elapsed.TotalMilliseconds;
            if(ms-lastFrame<8) return;
            lastFrame=ms;
            double duration=erase ? 1600 : 2000;
            double end=erase ? Math.Max(duration,release+460) : duration;
            if(ms>=end) { Finish(erase); return; }
            double progress=Math.Min(1,ms/duration);
            double wipe=erase && ms>=release ? 1.04*Smooth((ms-release)/(end-release)) : -1;
            // Hold a complete, visible logo on slow starts. Stop spending CPU on the hold.
            if (erase && ms>=duration && double.IsPositiveInfinity(release))
            {
                Unsubscribe();
                logo.Source=art;
                return;
            }
            scale.ScaleX=scale.ScaleY=erase ? 1 : 1-.06*Math.Pow(1-progress,4);
            paint!.Paint(progress,wipe,erase,rainbow);
        }

        public void Finish(bool hide)
        {
            if(Current(logo)!=this) return;
            Unsubscribe();
            timer.Tick-=Fallback;
            logo.Loaded-=Loaded;
            logo.Unloaded-=Unloaded;
            logo.ClearValue(PlaybackProperty);
            logo.Source=art;
            logo.Opacity=hide ? 0 : 1;
            logo.RenderTransform=Transform.Identity;
            completion.TrySetResult();
            if(!hide && glow && paint!=null && logo.IsLoaded) Bloom(logo);
        }
    }

    private static void Bloom(Image logo)
    {
        var halo = new DropShadowEffect { Color = Color.FromRgb(0x3F, 0xB0, 0xF5), ShadowDepth = 0, BlurRadius = 0, Opacity = 0.75 };
        logo.Effect = halo;
        var bloom = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(900) };
        bloom.KeyFrames.Add(new EasingDoubleKeyFrame(30, KeyTime.FromPercent(0.35), new SineEase { EasingMode = EasingMode.EaseOut }));
        bloom.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), new SineEase { EasingMode = EasingMode.EaseInOut }));
        bloom.Completed += (_, _) => { if (ReferenceEquals(logo.Effect, halo)) logo.Effect = null; };
        halo.BeginAnimation(DropShadowEffect.BlurRadiusProperty, bloom);
    }
}
