using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        ViewModel = new MainViewModel(DispatcherQueue);
        InitializeComponent();
        Title = "EstudIA";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(720, 640));

        // Cerrar la ventana a mitad de una grabación no la pierde (se recupera al abrir), pero se pregunta antes.
        AppWindow.Closing += async (_, e) =>
        {
            if (!ViewModel.IsRecording) return;
            e.Cancel = true;
            var strings = new ResourceLoader();
            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = strings.GetString("CloseWhileRecordingTitle"),
                Content = strings.GetString("CloseWhileRecordingBody"),
                PrimaryButtonText = strings.GetString("CloseWhileRecordingStop"),
                CloseButtonText = strings.GetString("CloseWhileRecordingKeep"),
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                ViewModel.ToggleRecordingCommand.Execute(null);
                Close();
            }
        };
    }
}
