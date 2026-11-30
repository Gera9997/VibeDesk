using System.Windows;
using System.Windows.Input;

namespace VibeDesk.UI
{
    public partial class RenameRecentWindow : Window
    {
        public string? ResultAlias { get; private set; }

        public RenameRecentWindow(string formattedId, string? currentAlias)
        {
            InitializeComponent();
            TxtSubtitle.Text = $"Vibe ID: {formattedId} (оставьте пустым для сброса)";
            TxtAlias.Text = currentAlias ?? string.Empty;
            Loaded += (_, _) =>
            {
                TxtAlias.Focus();
                TxtAlias.SelectAll();
            };
        }

        private void TxtAlias_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SaveAndClose();
            }
            else if (e.Key == Key.Escape)
            {
                Close();
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e) => SaveAndClose();

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void SaveAndClose()
        {
            ResultAlias = TxtAlias.Text.Trim();
            DialogResult = true;
            Close();
        }
    }
}
