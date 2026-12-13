using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AssEmbly.DebuggerGUI
{
    /// <summary>
    /// Interaction logic for DialogPopup.xaml
    /// </summary>
    public partial class DialogPopup : Window
    {
        public const string ErrorIcon = "avares://AssEmbly.DebuggerGUI/Icons/cross-circle-32.png";
        public const string QuestionIcon = "avares://AssEmbly.DebuggerGUI/Icons/question-32.png";

        public string InputText
        {
            get => inputBox.Text ?? "";
            set => inputBox.Text = value;
        }

        public DialogPopup(string message, string title, string image, bool showInputBox = false)
        {
            InitializeComponent();

            Title = title;
            messageText.Text = message;
            dialogImage.Source = new Bitmap(AssetLoader.Open(new Uri(image)));

            if (showInputBox)
            {
                inputBox.IsVisible = true;
                inputBox.Focus();
            }
            else
            {
                inputBox.IsVisible = false;
            }
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            Close(true);
        }

        private void inputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                Close(true);
            }
        }
    }
}
