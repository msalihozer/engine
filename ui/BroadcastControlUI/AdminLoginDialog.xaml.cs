using System.Windows;

namespace BroadcastControlUI;

public partial class AdminLoginDialog : Window
{
    private const string RequiredUser = "admin";
    private const string RequiredPass = "Passw0rd*";

    public AdminLoginDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UserBox.Focus();
        };
    }

    private void LoginBtn_Click(object sender, RoutedEventArgs e)
    {
        string user = UserBox.Text.Trim();
        string pass = PassBox.Password;

        if (string.Equals(user, RequiredUser, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pass, RequiredPass, StringComparison.Ordinal))
        {
            DialogResult = true;
            Close();
            return;
        }

        ErrorText.Text = "Hatalı kullanıcı adı veya şifre!";
        PassBox.Clear();
        PassBox.Focus();
    }
}
