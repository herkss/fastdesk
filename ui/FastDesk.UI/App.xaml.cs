using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

public partial class App : Application
{
    public static FastDeskCore Core { get; private set; } = null!;
    public static string DataRoot { get; private set; } = "";
    private static bool _restart;
    private static Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "FastDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        // Started elevated (e.g. "FastDesk 실행" at the end of an older installer): Windows blocks
        // dragging files in from Explorer / the desktop into an elevated window, so start again as
        // the signed-in user through Explorer and leave.
        if (e.Args.Length == 0 && Elevation.IsSplitTokenElevated() && Elevation.RelaunchAsUser())
        {
            Shutdown(0);
            return;
        }

        // %AppData%\FastDesk holds the recipe DB, blob store, tile cache and the printer Inbox spool.
        DataRoot = Environment.GetEnvironmentVariable("FASTDESK_ROOT")
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastDesk");
        // One FastDesk per desk: a second start (e.g. double-clicking a received .fdshare
        // attachment) hands its files to the running window and exits.
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(DataRoot.ToLowerInvariant())))[..16];
        _single = new Mutex(true, @"Local\FastDesk." + key, out bool first);
        if (!first && Forward(key, e.Args))
        {
            _single.Dispose();
            _single = null;
            Shutdown(0);
            return;
        }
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
        // UI language (fixed for this run) and theme, both stored in the desk's settings table.
        L.Init(GetSetting("ui.language"));
        // Dark is the default theme: a theme saved by an older version is switched to dark once;
        // a theme picked after that is kept.
        if (GetSetting("ui.theme_dark_default") is null)
        {
            SaveSetting("ui.theme", Themes.DefaultId);
            SaveSetting("ui.theme_dark_default", "1");
        }
        Themes.Apply(GetSetting("ui.theme"));
        Appearance.Load(GetSetting);

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        // `FastDesk.exe file.pdf …` or `FastDesk.exe work.fdesk` from Explorer.
        if (e.Args.Length > 0) main.OpenFromCommandLine(e.Args);
        Listen(key, main);
    }

    /// <summary>Send the command line to the running instance. False if none answers.</summary>
    private static bool Forward(string key, string[] args)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", "FastDesk.Open." + key, PipeDirection.Out);
            pipe.Connect(3000);
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", args.Select(Path.GetFullPath)));
            pipe.Write(bytes);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static void Listen(string key, MainWindow main)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream("FastDesk.Open." + key, PipeDirection.In, 1);
                    pipe.WaitForConnection();
                    using var ms = new MemoryStream();
                    pipe.CopyTo(ms);
                    var args = Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    main.Dispatcher.BeginInvoke(() =>
                    {
                        main.BringToFront();
                        if (args.Length > 0) main.OpenFromCommandLine(args);
                    });
                }
                catch (Exception) { Thread.Sleep(500); }
            }
        }) { IsBackground = true, Name = "FastDesk open-file pipe" };
        t.Start();
    }

    private static string? GetSetting(string key)
    {
        try { return Core.Call<string?>("settings.get", new { key }); }
        catch (CoreException) { return null; }
    }

    private static void SaveSetting(string key, string value)
    {
        try { Core.Do("settings.set", new { key, value }); }
        catch (CoreException) { }
    }

    /// <summary>Switch the theme immediately and remember it.</summary>
    public static void SetTheme(string id)
    {
        Themes.Apply(id);
        SaveSetting("ui.theme", Themes.Current.Id);
    }

    /// <summary>Change a look option (grid, 화면 고정 control, menu icons) immediately and remember it.</summary>
    public static void SetAppearance(string key, string value) => Appearance.Set(key, value, SaveSetting);

    /// <summary>Remember the language; it applies after a restart, which is offered right away.</summary>
    public static void SetLanguage(string code, Window owner)
    {
        SaveSetting("ui.language", code);
        if (code == L.Setting) return; // back to the language already in use
        var ask = MessageBox.Show(owner, L.T("언어 설정은 다시 시작한 뒤 적용됩니다. 지금 다시 시작할까요?"), "FastDesk",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        _restart = true;
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Core?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
        // Start the new instance only after the engine has released the desk database.
        if (_restart && Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
    }
}
