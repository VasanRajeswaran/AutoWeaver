using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;
namespace AutoWeaver;
public sealed class WorkflowPasswordWindow : Window
{
    private readonly PasswordBox _password=new(), _confirm=new();
    private readonly CheckBox _save=new() { Content="Save The Decrypt Key Locally" };
    private readonly TextBlock _error=UiTheme.Help("");
    public string Password => _password.Password;
    public bool SaveKey => _save.IsChecked==true;
    public WorkflowPasswordWindow(bool encrypt=false)
    {
        SetResourceReference(StyleProperty,typeof(Window)); Title=encrypt?"Encrypt Workflow":"Unlock Workflow"; Width=490;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;ResizeMode=ResizeMode.NoResize;
        var panel=new StackPanel { Margin=HostableWindow.PagePadding };
        panel.Children.Add(UiTheme.Help(encrypt?"Encrypt the workflow and all saved versions. Use a long, unique password; it cannot be recovered if lost. Existing copies outside this file are not encrypted automatically.":"Enter the password for this workflow. Without a locally saved key, each new run asks again."));
        panel.Children.Add(UiTheme.Body("Password"));panel.Children.Add(_password);
        if(encrypt){panel.Children.Add(UiTheme.Body("Confirm password"));panel.Children.Add(_confirm);}
        panel.Children.Add(_save);panel.Children.Add(UiTheme.Help("Saved keys are protected for this Windows account. Other computers still need the password."));panel.Children.Add(_error);
        panel.Children.Add(UiTheme.ActionRow(UiTheme.Button(encrypt?"Encrypt":"Unlock",()=>{if(Password.Length==0 || encrypt && (Password.Length<12 || Password!=_confirm.Password)){_error.Text="Enter matching passwords of at least 12 characters.";return;}DialogResult=true;}),UiTheme.Button("Cancel",()=>DialogResult=false)));
        Content=panel;
    }
}
internal static class WorkflowAccess
{
    internal static Workflow? Recover(Window owner,string path)
    {
        try{return WorkflowDatabase.Recover(path);}catch(WorkflowLockedException){}
        while(true)
        {
            var prompt=new WorkflowPasswordWindow{Owner=owner};if(prompt.ShowDialog()!=true)return null;
            var authorized=false;
            foreach(var candidate in new[]{path,path+".previous.awflow"})
            {
                if(!WorkflowKeys.IsEncrypted(candidate))continue;
                try{WorkflowDatabase.AuthorizeRecovery(candidate,prompt.Password,prompt.SaveKey);authorized=true;}catch(System.IO.InvalidDataException){}
            }
            if(authorized)return WorkflowDatabase.Recover(path);
            UiDialog.Show(owner,"Incorrect password, or no readable recovery source is available.","Cannot unlock recovery source");
        }
    }
    internal static Workflow? Open(Window owner,string path,bool fresh=false,string? schedule=null)
    {
        if(!WorkflowKeys.IsEncrypted(path))return WorkflowStore.ReadFile(path);
        if(WorkflowKeys.HasLocal(path)) { try{return WorkflowStore.ReadFile(path);}catch(System.IO.InvalidDataException){} }
        if(!fresh) {try{return WorkflowStore.ReadFile(path);}catch(Exception ex) when(ex is System.IO.IOException or System.IO.InvalidDataException){} }
        while(true)
        {
            var prompt=new WorkflowPasswordWindow { Owner=owner };if(prompt.ShowDialog()!=true)return null;
            try{return WorkflowDatabase.Unlock(path,prompt.Password,prompt.SaveKey);}
            catch(System.IO.InvalidDataException ex){UiDialog.Show(owner,ex.Message,"Cannot unlock workflow");}
        }
    }
}
