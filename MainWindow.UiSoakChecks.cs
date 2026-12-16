using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public sealed partial class WorkflowManagerWindow
{
    internal int VisibleRecipesForCheck => _recipes.Items.Count;
}

public partial class MainWindow
{
    internal static async Task CheckUiSoakAsync(string report, int loops)
    {
        if(!TestIsolation.Active || TestIsolation.Root==null || loops is < 1 or > 5000)
            throw new InvalidOperationException("An isolated check and 1 to 5000 cycles are required.");
        RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
        File.WriteAllText(report,"");
        void Note(string msg)=>File.AppendAllText(report, $"{DateTime.Now:HH:mm:ss} {msg}\n");
        async Task Idle()=> await Dispatcher.CurrentDispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
        bool failed=false;
        Note($"Runtime {typeof(MainWindow).Assembly.GetName().Version}, cycles {loops}, software mode");
        var w=new MainWindow{RunSelfTestOnLoad=true,UiPreviewMode=true,ShowActivated=false,ShowInTaskbar=false,
            Left=-18000,Top=-18000,Width=1450,Height=920,LazyBrowserForChecks=true,WindowStartupLocation=WindowStartupLocation.Manual};
        w.Show();
        for(int i=0;i<500 && !w._ready;i++)await Task.Delay(40);
        if(!w._ready)throw new Exception("Not ready");
        var list=w.StepsList;
        var tabs=w.SideTabs;
        var logtab=w.LogTab;
        var logo=w.PlaceholderLogo;
        var sample=new Workflow{Name="Local sample",StartUrl="https://example.invalid/", Steps=new(){new(){Kind="wait",Label="Wait",DelayMs=100}}};
        var path=Path.Combine(TestIsolation.Root!,"ui-soak.awflow");
        new WorkflowStore().SaveAs(sample,path);
        WorkflowDatabase.InitializeRecipes(path);
        var weakDocs=new List<WeakReference>();
        var weakDialogs=new List<WeakReference>();
        var times=new List<double>();
        using var p=Process.GetCurrentProcess();
        var sw=Stopwatch.StartNew();
        long initialManaged=0,initialPrivate=0;
        int initialHandles=0,initialGdi=0,initialUser=0;
        async Task Sample(int i) {
            await Idle();
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            await Idle();
            p.Refresh();
            long m=GC.GetTotalMemory(true),mem=p.PrivateMemorySize64;
            int h=p.HandleCount,g=(int)GetGuiResources(p.Handle,0),u=(int)GetGuiResources(p.Handle,1);
            if(i==20) (initialManaged,initialPrivate,initialHandles,initialGdi,initialUser)=(m,mem,h,g,u);
            int doc=weakDocs.Count(t=>t.IsAlive),dialogs=weakDialogs.Count(t=>t.IsAlive);
            Note($"cycle={i} seconds={sw.Elapsed.TotalSeconds:F1} private={mem/1048576d:F1} managed={m/1048576d:F2} handles={h} gdi={g} user={u} liveDocuments={doc} liveDialogs={dialogs} windows={Application.Current.Windows.Count} medianMs={times.Order().ElementAt(times.Count/2):F1}");
            if(i>=40 && (doc>4 || dialogs>3 || m-initialManaged>30*1048576 || mem-initialPrivate>120*1048576 || h-initialHandles>150 || g-initialGdi>35 || u-initialUser>35))
                {failed=true; Note("WARN retention or resource limit exceeded");}
        }
        // Scope each iteration separately so a compiler-generated async state machine
        // for the runner cannot hold the last window and document during collection.
        async Task OneCycle(int i)
        {
                var t=Stopwatch.StartNew();
                var doc=new Workflow{Name="Test "+i};
                for(int n=0;n<(i%5==0?2000:250);n++)doc.Steps.Add(new WorkflowStep{Kind="wait",Label=$"Wait {n}",DelayMs=100});
                w.SetWorkflow(doc);
                weakDocs.Add(new WeakReference(doc));
                w.Width=i%2==0?1380:1010;
                w.SideColumn.Width=new GridLength(i%2==0?460:302);
                list.SelectedIndex=doc.Steps.Count-1;list.ScrollIntoView(list.SelectedItem);
                await Idle();
                if(list.SelectedItem!=doc.Steps[^1]) throw new Exception("Selection lost during resize");
                if(i%5==0)
                {
                    var first=w.TopVisibleStep();
                    if(first==null || doc.Steps.IndexOf(first)<doc.Steps.Count-100)
                        throw new Exception("Scrolled view did not identify a visible row near the end.");
                }
                tabs.SelectedItem=logtab;
                for(int j=0;j<75;j++) w.Log($"Step {j} passed after {i} ms");
                await Idle();
                tabs.SelectedIndex=0;
                LogoAnimation.Play(logo);
                var manager=new WorkflowManagerWindow(sample,_=>{}){Owner=w,ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,Top=-18000,Left=-18000};
                weakDialogs.Add(new WeakReference(manager));
                manager.Show();
                var selector=((DockPanel)manager.Content).Children.OfType<TabControl>().Single();
                selector.SelectedIndex=1;
                await Idle();
                if(manager.VisibleRecipesForCheck!=1)throw new Exception("Recipe missing");
                selector.SelectedIndex=0;
                await Idle();manager.Close();
                w.SetWorkflow(new Workflow{Name="Empty"});
                await Idle();
                times.Add(t.Elapsed.TotalMilliseconds);
        }
        try
        {
            for(int i=1;i<=loops;i++)
            {
                await OneCycle(i);
                if(i%20==0 || i==loops || i==1)await Sample(i);
                if(i%10==0) await Task.Delay(2050); else await Task.Delay(75);
            }
            await Task.Delay(3000);await Sample(loops);
            if(weakDocs.Any(d=>d.IsAlive) || weakDialogs.Any(d=>d.IsAlive))
                throw new InvalidOperationException("Workflow documents or manager windows remained alive after closing.");
            if(failed)throw new InvalidOperationException("Resource budget exceeded. See samples.");
            Note($"DONE {loops} loops, {loops*75} log lines, p95 {times.Order().ElementAt((int)(times.Count*.95)):F0}ms");
        } finally {w.Close();}
    }
}
