using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace MicMuteWidget;

public partial class App : Application
{
    private static void WriteErrorLog(string message)
    {
        try
        {
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "error.log"), entry);

            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            for (int i = 0; i < 5 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MicMuteWidget.csproj")))
                {
                    File.AppendAllText(Path.Combine(dir.FullName, "error.log"), entry);
                    break;
                }
                dir = dir.Parent;
            }
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            WriteErrorLog(args.ExceptionObject?.ToString() ?? "Unknown AppDomain error");
        };

        DispatcherUnhandledException += (_, args) =>
        {
            WriteErrorLog(args.Exception.ToString());
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteErrorLog(args.Exception.ToString());
            args.SetObserved();
        };

        base.OnStartup(e);
    }
}
