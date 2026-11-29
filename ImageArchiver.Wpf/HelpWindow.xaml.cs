using System.Windows;

namespace ImageArchiver.Wpf;

/// <summary>Explains the options and tools. Opened with F1 or the help button, without blocking the main window.</summary>
public partial class HelpWindow : Window
{
    public HelpWindow() => InitializeComponent();

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
