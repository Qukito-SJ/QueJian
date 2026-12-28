using System.Runtime;
using System.Windows;
using System.Windows.Media.Animation;
using QueJian.Views;

namespace QueJian;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata(200));

        DispatcherUnhandledException += (_, args) =>
        {
            ModernDialog.Show(Current?.MainWindow, "雀剪 — 异常提示",
                $"发生未处理异常：{args.Exception.Message}\n\n{args.Exception.StackTrace}",
                DialogIconKind.Error);
            args.Handled = true;
        };

        base.OnStartup(e);
    }
}
