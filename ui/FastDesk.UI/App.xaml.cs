using System.IO;
using System.Windows;
using FastDesk.Core;

namespace FastDesk.UI;

public partial class App : Application
{
    public static FastDeskCore Core { get; private set; } = null!;
    public static string DataRoot { get; private set; } = "";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "FastDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        // %AppData%\FastDesk holds the recipe DB, blob store, tile cache and the printer Inbox spool.
        DataRoot = Environment.GetEnvironmentVariable("FASTDESK_ROOT")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastDesk");
        var exeDir = AppContext.BaseDirectory;
        try
        {
            Core = new FastDeskCore(DataRoot, new
            {
                pdfium_dir = exeDir,
                start_ingest = true,
                inbox_dir = Path.Combine(DataRoot, "Inbox"),
                l1_bytes = 768L << 20,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"엔진을 시작할 수 없습니다 / Engine failed to start:\n{ex.Message}", "FastDesk",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        // Local date for "Print yyyy-mm-dd" auto-bind binders.
        Core.Do("settings.set", new { key = "tz_offset_minutes", value = ((int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes).ToString() });

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        // `FastDesk.exe file.pdf …` or `FastDesk.exe work.fdesk` from Explorer.
        if (e.Args.Length > 0) main.OpenFromCommandLine(e.Args);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Core?.Dispose();
        base.OnExit(e);
    }
}
