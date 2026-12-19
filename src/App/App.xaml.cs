using System.Windows;
using System.Windows.Threading;
using PhotoConsolidator.Core;

namespace PhotoConsolidator.App;

public partial class App : Application
{
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // "--state <folder>" keeps a separate set of settings, used for testing.
        int at = Array.IndexOf(e.Args, "--state");
        var folder = at >= 0 && at + 1 < e.Args.Length ? Path.GetFullPath(e.Args[at + 1]) : StateStore.DefaultFolder;
        _single = new Mutex(true, @"Local\FamilyPhotoConsolidator" + (at >= 0 ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToUpperInvariant())))[..16] : ""), out var first);
        if (!first)
        {
            MessageBox.Show("Family Photo Consolidator is already running.", "Family Photo Consolidator");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnUnhandled;
        try
        {
            var store = new StateStore(folder);
            bool imported = store.ApplyImport();
            var main = new MainWindow(store);
            main.Show();
            if (imported) main.Say("Imported settings are in use. The previous ones are in the Backups folder.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show("The app could not start.\n\n" + ex.Message, "Family Photo Consolidator", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show("Something went wrong. No photo is changed outside a confirmed operation.\n\n" + e.Exception.Message, "Family Photo Consolidator", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
