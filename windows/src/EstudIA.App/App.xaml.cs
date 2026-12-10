using Microsoft.UI.Xaml;

namespace EstudIA.App;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    /// <summary>%LOCALAPPDATA%\EstudIA: todo lo de la app vive aquí.</summary>
    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EstudIA");

    public static string RecordingsFolder => Path.Combine(DataFolder, "Grabaciones");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Directory.CreateDirectory(RecordingsFolder);
        _window = new MainWindow();
        _window.Activate();
    }
}
