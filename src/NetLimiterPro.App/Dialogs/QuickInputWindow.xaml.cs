using System.Windows;

namespace NetLimiterPro.App.Dialogs;

public partial class QuickInputWindow : Window
{
    private readonly bool _isPassword;
    public string ResultText => _isPassword ? PwdInput.Password : TxtInput.Text.Trim();

    public QuickInputWindow(string title, string prompt, string defaultValue = "", string hint = "", bool isPassword = false)
    {
        InitializeComponent();
        Title = title;
        TxtPrompt.Text = prompt;
        TxtHint.Text = hint;
        _isPassword = isPassword;

        if (isPassword)
        {
            TxtInput.Visibility = Visibility.Collapsed;
            PwdInput.Visibility = Visibility.Visible;
            Loaded += (_, _) => PwdInput.Focus();
        }
        else
        {
            TxtInput.Text = defaultValue;
            Loaded += (_, _) => { TxtInput.Focus(); TxtInput.SelectAll(); };
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
