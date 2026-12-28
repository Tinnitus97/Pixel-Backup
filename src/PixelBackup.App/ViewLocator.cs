using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PixelBackup.App.ViewModels;
using PixelBackup.App.Views;

namespace PixelBackup.App;

/// <summary>
/// Ordnet jedem Ansichtsmodell seine Ansicht zu (…ViewModel → …View).
///
/// Fest aufgezählt statt über den Namen gesucht: Mit Native AOT gibt es
/// Type.GetType nur für Typen, von denen der Compiler weiß. Eine neue Seite
/// braucht deshalb hier eine Zeile.
/// </summary>
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        null => null,
        BackupViewModel => new BackupView(),
        ComponentsViewModel => new ComponentsView(),
        DevicesViewModel => new DevicesView(),
        LibraryViewModel => new LibraryView(),
        LogViewModel => new LogView(),
        RestoreViewModel => new RestoreView(),
        SettingsViewModel => new SettingsView(),
        _ => new TextBlock { Text = "Ansicht nicht gefunden: " + param.GetType().FullName }
    };

    public bool Match(object? data) => data is ViewModelBase;
}
