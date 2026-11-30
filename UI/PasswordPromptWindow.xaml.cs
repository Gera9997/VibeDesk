using System.Windows;
using System.Windows.Input;

namespace VibeDesk.UI
{
    public partial class PasswordPromptWindow : Window
    {
        private string? _enteredPassword;

        public PasswordPromptWindow(string sasDisplay, string? customHint = null)
        {
            InitializeComponent();
            TxtSasHint.Text = $"Код сверки (SAS): {sasDisplay}";
            if (!string.IsNullOrWhiteSpace(customHint))
            {
                TxtSubtitle.Text = customHint;
            }
            Loaded += (_, _) => PwdInput.Focus();
        }

        public string? PromptPassword()
        {
            ShowDialog();
            return _enteredPassword;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void BtnSubmit_Click(object sender, RoutedEventArgs e)
        {
            _enteredPassword = PwdInput.Password;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _enteredPassword = null;
            Close();
        }
    }
}
