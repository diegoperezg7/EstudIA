using EstudIA.Core.Library;
using EstudIA.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EstudIA.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        // Resúmenes con la gráfica (Vulkan); si no la hay o falla, con el procesador.
        LLama.Native.NativeLibraryConfig.All.WithVulkan(true).WithAutoFallback(true);
        InitializeComponent();
    }

    /// <summary>%LOCALAPPDATA%\EstudIA: todo lo de la app vive aquí.</summary>
    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EstudIA");

    public static string RecordingsFolder => Path.Combine(DataFolder, "Grabaciones");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Directory.CreateDirectory(RecordingsFolder);
        Library library;
        try
        {
            library = Library.Open(Path.Combine(DataFolder, "biblioteca.db"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nunca se crea una biblioteca nueva encima de una que no abre: se dice por qué y no se toca nada.
            _window = new Window
            {
                Title = "EstudIA",
                Content = new TextBlock { Text = ex.Message, Margin = new Thickness(32), TextWrapping = TextWrapping.Wrap },
            };
            _window.Activate();
            return;
        }
        var models = new ModelStore(Path.Combine(DataFolder, "Modelos"), new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
        _window = new MainWindow(library, models);
        _window.Activate();
    }
}
