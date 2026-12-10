using EstudIA.Core.Library;
using EstudIA.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    public CloudViewModel Cloud { get; }

    public MainWindow(Library library, ModelStore models)
    {
        ViewModel = new MainViewModel(DispatcherQueue, library, models);
        Cloud = new CloudViewModel(DispatcherQueue, library);
        InitializeComponent();
        Title = "EstudIA";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1040, 720));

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

    /// <summary>Intro envía la pregunta.</summary>
    private void ChatBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        if (ViewModel.Chat.SendCommand.CanExecute(null)) ViewModel.Chat.SendCommand.Execute(null);
    }
}
