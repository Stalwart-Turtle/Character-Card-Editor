using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace CharacterCardEditor;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppSettings.Load();
        // Safety net: a card editor must never die silently on a bad file.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report(e.Exception);
        e.Handled = true; // stay alive; the user can close the window normally
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        => Report(e.ExceptionObject as Exception);

    private static void Report(Exception? ex)
    {
        var detail = ex?.ToString() ?? "unknown error";
        try { CharacterCardEditor.MainWindow.Current?.FlushPendingEdits(); } catch { /* best effort */ }
        try
        {
            var log = Path.Combine(AppContext.BaseDirectory, "crash.log");
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{detail}\n\n");
        }
        catch { /* logging must never throw */ }

        MessageBox.Show(
            "Character Card Editor hit an unexpected error and could not complete that action.\n" +
            "The card file on disk has NOT been modified.\n\n" +
            (detail.Length > 400 ? detail[..400] + "…" : detail) +
            "\n\nFull details: crash.log next to the executable.",
            "Unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}