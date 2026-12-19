using System.Windows;

namespace EasyModels.Views;

/// <summary>A small dark yes/no dialog that matches the app, instead of the light system message box.</summary>
public partial class ConfirmDialog : Window
{
    ConfirmDialog() => InitializeComponent();

    public static bool Ask(Window? owner, string title, string body, string yes, string no = "Cancel")
    {
        var d = new ConfirmDialog { Owner = owner };
        d.TitleText.Text = title;
        d.BodyText.Text = body;
        d.BodyText.Visibility = string.IsNullOrEmpty(body) ? Visibility.Collapsed : Visibility.Visible;
        d.YesButton.Content = yes;
        d.NoButton.Content = no;
        if (owner is null) d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true;
    }

    void Yes_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    void No_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
