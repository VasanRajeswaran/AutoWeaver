using AutoWeaver.Models;
using AutoWeaver.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoWeaver;

public partial class MainWindow
{
    internal static async Task CheckStepsDesignAsync(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolated checks only.");
        File.WriteAllText(report,"Steps editor layout\n");
        var w=new MainWindow { RunSelfTestOnLoad=true, UiPreviewMode=true, LazyBrowserForChecks=true,
            ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-20000, Top=-20000, Width=1360, Height=980 };
        try
        {
            w.Show();
            for(var i=0;i<200 && !w._ready;i++) await Task.Delay(50);
            if(!w._ready) throw new TimeoutException("Studio not ready.");
            w.PreviewGroups();
            var flow=w._workflow;
            flow.Name="Customer onboarding";
            flow.Steps[1].Label="Enter email address";
            flow.Steps[1].Selector="input[name='email']";
            flow.Steps[1].Value="{{customer.email}}";
            flow.Steps[2].ApiEndpoint="";
            flow.Steps[4].ApiEndpoint="https://example.test/items";
            flow.Steps[4].Label="Find a product";
            flow.Steps[0].Status="Passed";
            flow.Steps[2].Status="";
            w.StepsList.SelectedIndex=1;
            var errors = new List<string>();
            int colorChecks = 0;
            void VerifyButtons(FrameworkElement region)
            {
                var buttons = Descendants<Button>(region).Where(b => b.IsVisible).ToArray();
                if (region==w.StepCommandBar && buttons.Length!=10)
                    throw new InvalidOperationException("Step commands missing.");
                if (region==w.ToolbarBar)
                {
                    if(buttons.Length!=16) errors.Add($"FAIL {buttons.Length} browser commands at {region.ActualWidth}");
                    if(w.AddressBox.ActualWidth<145) errors.Add($"FAIL address too narrow: {w.AddressBox.ActualWidth} at {region.ActualWidth}");
                }
                var occupied=new List<Rect>();
                if(region==w.ToolbarBar)
                    foreach(var field in new[]{w.AddressBox,w.RepeatBox})
                        occupied.Add(new Rect(field.TranslatePoint(new Point(),region),field.RenderSize));
                foreach(var button in buttons)
                {
                    var pos=button.TranslatePoint(new Point(),region);
                    var area=new Rect(pos,button.RenderSize);
                    var name=System.Windows.Automation.AutomationProperties.GetName(button);
                    if(string.IsNullOrWhiteSpace(name)||area.Width<23||area.Height<22||area.Left<-.5||area.Top<-.5||area.Bottom>region.ActualHeight+.5||area.Right>region.ActualWidth+.5||
                        occupied.Any(other=>Rect.Intersect(area,other) is {Width:>0.5,Height:>0.5}))
                        errors.Add($"FAIL button bounds or accessible name: {name} {area} at {region.ActualWidth}.");
                    occupied.Add(area);
                    if(button.Template.FindName("Caption",button) is FrameworkElement caption && caption.ActualWidth>area.Width+0.5)
                        errors.Add($"FAIL clipped label: {name} ({caption.ActualWidth} > {area.Width}) at {region.ActualWidth}.");
                }
            }
            foreach (var width in new[]{280,300,310,320,334,344,360,380,420,424,520,534,584,624,644,669,720,360})
            {
                w.SideColumn.Width=new GridLength(width);
                w.UpdateLayout(); await Task.Delay(110);
                w.UpdateLayout();
                VerifyButtons(w.StepCommandBar);
                VerifyButtons((StackPanel)w.WorkflowManagerButton.Parent);
                if(w.WorkflowManagerButton.Content!=null || w.WorkflowManagerButton.ActualWidth!=30 ||
                   string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(w.WorkflowManagerButton)))
                    throw new InvalidOperationException($"Workflow Manager must remain a named icon-only button at width {width}.");
                VerifyButtons(w.EditorPanel);
                colorChecks += UiLayoutChecks.CheckButtonColors(w.SidePanel, errors);
                Capture(w.SidePanel,"steps-"+width);
            }

            w.Width=1820;
            w.SideColumn.Width=new GridLength(280);
            w.ToolbarBar.HorizontalAlignment=HorizontalAlignment.Left;
            w.AddressBox.Text="https://example.test/orders";
            w.SetSpeed(0.5);
            w.RepeatBox.Text="100";
            foreach(var width in new[]{420,505,544,545,634,635,799,800,819,820,800,799,924,925,1014,1015,1120,1149,1150,1180,1320,420})
            {
                w.ToolbarBar.Width=width;
                w.UpdateLayout();
                await Task.Delay(45);
                w.UpdateLayout();
                if(w.ToolbarBar.ActualWidth!=width) errors.Add($"FAIL requested toolbar {width}, got {w.ToolbarBar.ActualWidth}");
                VerifyButtons(w.ToolbarBar);
                colorChecks += UiLayoutChecks.CheckButtonColors(w.ToolbarBar, errors);
                if (width == 1320)
                {
                    foreach (var state in new[] { "busy", "waiting", "paused", "error", "idle" })
                    {
                        w.AiModeStateChanged(state);
                        w.UpdateLayout();
                        if (UiLayoutChecks.CheckButtonColors(w.ToolbarBar, errors) < 6 ||
                            w.AiModeIcon.Foreground != w.AiModeLabel.Foreground)
                            errors.Add("FAIL toolbar colors in state " + state);
                    }
                }
                var record=w.RecordLabel.Text;
                var ai=w.AiModeLabel.Text;
                w.RecordLabel.Text="Finish Recording";
                w.AiModeLabel.Text="AI Needs You";
                w.UpdateLayout();
                VerifyButtons(w.ToolbarBar);
                w.RecordLabel.Text=record;
                w.AiModeLabel.Text=ai;
                w.UpdateLayout();
                Capture(w.ToolbarBar,"browser-"+width);
            }

            void Capture(FrameworkElement side,string name)
            {
                var target=new RenderTargetBitmap((int)Math.Ceiling(side.ActualWidth),(int)Math.Ceiling(side.ActualHeight),96,96,PixelFormats.Pbgra32);
                var canvas=new DrawingVisual();
                using (var dc=canvas.RenderOpen())
                    dc.DrawRectangle(new VisualBrush(side){Stretch=Stretch.Fill},null,new Rect(side.RenderSize));
                target.Render(canvas);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(target));
                using var stream=File.Create(Path.Combine(AppContext.BaseDirectory,name+".png"));
                png.Save(stream);
                File.AppendAllText(report,$"{name} rendered {target.PixelWidth} x {target.PixelHeight}\n");
            }
            File.AppendAllText(report, $"{colorChecks} icon and label comparisons across editor and browser widths\n");
            if (errors.Count != 0)
            {
                File.AppendAllLines(report,errors);
                throw new InvalidOperationException("Button layout checks failed.");
            }
            File.AppendAllText(report,"ALL PASSED\n");
        }
        finally {w._dirty=false;w.Close();}
    }
}
