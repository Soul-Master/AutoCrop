using Microsoft.UI.Xaml;

namespace AutoCrop;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow(Environment.GetCommandLineArgs().Skip(1).FirstOrDefault());
        _window.Activate();
    }
}
