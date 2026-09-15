using System.ComponentModel;
using System.Windows;

namespace RNTRCDigital;

public partial class AccessValidationWindow : Window
{
    private bool _canClose;

    public AccessValidationWindow()
    {
        InitializeComponent();
        Closing += AccessValidationWindow_Closing;
    }

    public void CompleteAndClose()
    {
        _canClose = true;
        Close();
    }

    private void AccessValidationWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_canClose)
        {
            e.Cancel = true;
        }
    }
}
