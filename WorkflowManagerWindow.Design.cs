using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
namespace AutoWeaver;
public sealed partial class WorkflowManagerWindow
{
    private DockPanel _recipeDetailPanel = null!;
    private readonly TextBlock _libraryCount = UiTheme.Help("");
    private readonly TextBlock _recipeHeading = new(){FontSize=22,FontWeight=FontWeights.SemiBold,Text="Select A Recipe",TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock _recipeBadge = UiTheme.Help("");
    private readonly TextBox _recipeSearch = new(){ToolTip="Search recipes by name",Margin=new Thickness(0,8,0,12)};
    private readonly TextBlock _versionCount = UiTheme.Help("");
    private static Border Card(UIElement child)=>new(){Child=child,Background=UiTheme.Panel,BorderBrush=UiTheme.Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),Padding=new Thickness(15)};
    private static TextBlock Section(string title)=>new(){Text=title,FontSize=14,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,8)};
    private static DataTemplate LibraryTemplate(string body)=>(DataTemplate)XamlReader.Parse("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>"+body+"</DataTemplate>");
    private void ApplyManagerDesign(TabControl sections)
    {
        Width=1160;Height=900;MinWidth=880;MinHeight=680;
        var shell = new DockPanel { Margin = new Thickness(20,16,20,14) };
        System.Windows.Automation.AutomationProperties.SetName(_versions,"Saved workflow versions");
        System.Windows.Automation.AutomationProperties.SetName(_changes,"Workflow changes");
        System.Windows.Automation.AutomationProperties.SetName(_steps,"Recorded steps");
        System.Windows.Automation.AutomationProperties.SetName(_recipes,"Recipe Library");
        System.Windows.Automation.AutomationProperties.SetName(_recipeVersions,"Recipe versions");
        System.Windows.Automation.AutomationProperties.SetName(_recipeComparison,"Recipe changes");
        var heading = new DockPanel { Margin = new Thickness(5,0,5,12) };
        var file = UiTheme.IconLabel("document_text_20_regular", System.IO.Path.GetFileNameWithoutExtension(_path));
        var fileName = (TextBlock)file.Children[1];
        fileName.MaxWidth = 395;
        fileName.TextTrimming = TextTrimming.CharacterEllipsis;
        var fileBadge = new Border { Child=file, Background=UiTheme.Raised, CornerRadius=new CornerRadius(7),
            Padding=new Thickness(10,6,10,6), VerticalAlignment=VerticalAlignment.Center, ToolTip=_path };
        DockPanel.SetDock(fileBadge,Dock.Right);
        heading.Children.Add(fileBadge);
        heading.Children.Add(UiTheme.WorkspaceHeader("workflow_script", "Workflow Manager"));
        DockPanel.SetDock(heading,Dock.Top);
        shell.Children.Add(heading);
        StyleTabs(sections, "history_20_regular", "arrow_shuffle_20_regular");
        shell.Children.Add(sections);
        Content=shell;
        _recipeBadge.Foreground=UiTheme.AccentText;
        _recipeBadge.FontWeight=FontWeights.SemiBold;
        _recipeBadge.FontSize=11;
        _recipeBadge.Margin=new Thickness(0,0,0,3);
        _libraryCount.Foreground=UiTheme.AccentText;
        System.Windows.Automation.AutomationProperties.SetName(_recipeSearch,"Search Recipes");
        System.Windows.Automation.AutomationProperties.SetName(_recipeName,"Recipe Name");
        _recipes.ItemTemplate=LibraryTemplate("""
          <StackPanel Margin="2,3" MaxWidth="250">
            <TextBlock Text="{Binding Name}" FontSize="14" FontWeight="SemiBold" TextWrapping="Wrap"/>
            <TextBlock Margin="0,5,0,0" Foreground="{DynamicResource Muted}"><Run Text="Version "/><Run Text="{Binding Version, Mode=OneWay}"/><Run Text="  ·  "/><Run Text="Steps: "/><Run Text="{Binding Steps, Mode=OneWay}"/></TextBlock>
            <TextBlock Margin="0,5,0,0" FontSize="11" Foreground="{DynamicResource AccentText}">
              <TextBlock.Style><Style TargetType="TextBlock"><Setter Property="Text" Value="RECIPE"/><Style.Triggers><DataTrigger Binding="{Binding SideRecipe}" Value="True"><Setter Property="Text" Value="SIDE RECIPE"/></DataTrigger><DataTrigger Binding="{Binding Enabled}" Value="False"><Setter Property="Text" Value="DISABLED"/></DataTrigger></Style.Triggers></Style></TextBlock.Style>
            </TextBlock>
          </StackPanel>
          """);
        _versions.ItemTemplate=LibraryTemplate("""
          <StackPanel Margin="2,3"><TextBlock Text="{Binding DisplaySavedAt}" TextTrimming="CharacterEllipsis" FontWeight="SemiBold"/><TextBlock Foreground="{DynamicResource Muted}" Margin="0,5,0,0"><Run Text="Recorded steps: "/><Run Text="{Binding StepCount, Mode=OneWay}"/></TextBlock><TextBlock Foreground="{DynamicResource AccentText}" FontSize="11" Margin="0,5,0,0"><TextBlock.Style><Style TargetType="TextBlock"><Setter Property="Text" Value="SAVED VERSION"/><Style.Triggers><DataTrigger Binding="{Binding Current}" Value="True"><Setter Property="Text" Value="CURRENT VERSION"/></DataTrigger></Style.Triggers></Style></TextBlock.Style></TextBlock></StackPanel>
          """);
        _recipeVersions.DisplayMemberPath="";
        _recipeVersions.ItemTemplate=LibraryTemplate("""
          <StackPanel Margin="2,3"><TextBlock FontWeight="SemiBold"><Run Text="Version "/><Run Text="{Binding Version, Mode=OneWay}"/><Run Text="  ·  "/><Run Text="Steps: "/><Run Text="{Binding Steps, Mode=OneWay}"/></TextBlock><TextBlock Text="{Binding SavedAt, StringFormat={}{0:dd MMM yyyy · HH:mm}}" Foreground="{DynamicResource Muted}" Margin="0,4,0,0"/></StackPanel>
          """);
        foreach(var box in new[]{_changes,_steps,_recipeComparison}){box.Padding=new Thickness(14);box.BorderThickness=new Thickness(0);box.FontSize=12;}
    }
    private static void StyleTabs(TabControl tabs, params string[] icons)
    {
        tabs.SetResourceReference(StyleProperty,"SegmentTabs");
        for (int i=0; i<icons.Length; i++)
        {
            var item=(TabItem)tabs.Items[i];
            var label=(string)item.Header;
            item.Header=UiTheme.IconLabel(icons[i],label);
            System.Windows.Automation.AutomationProperties.SetName(item,label);
            item.SetResourceReference(StyleProperty,"SegmentTab");
        }
    }
    private void FilterRecipes()
    {
        if(_recipes.ItemsSource==null)return;
        var view=CollectionViewSource.GetDefaultView(_recipes.ItemsSource);
        var query=_recipeSearch.Text.Trim();
        view.Filter=item=>item is Services.Recipes.RecipeInfo recipe && (query.Length==0||recipe.Name.Contains(query,StringComparison.OrdinalIgnoreCase));
        if(_recipes.SelectedItem is { } selected&&!view.Contains(selected))_recipes.SelectedItem=null;
        _libraryCount.Text=$"{_recipes.Items.Count} of {_catalog?.Recipes.Count??0} recipes";
    }
}
