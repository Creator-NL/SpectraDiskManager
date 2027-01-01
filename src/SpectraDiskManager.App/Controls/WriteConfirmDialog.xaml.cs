using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SpectraDiskManager.App.Interop;

namespace SpectraDiskManager.App.Controls;

public partial class WriteConfirmDialog : Window
{
    private readonly string _expectedPhrase;

    public WriteConfirmDialog(string operationTitle, string targetSummary, string warningBody, string expectedPhrase)
    {
        InitializeComponent();
        _expectedPhrase = expectedPhrase;
        OperationTitleText.Text = operationTitle;
        TargetSummaryText.Text = targetSummary;
        WarningBodyText.Text = warningBody;
        PromptLabelText.Text = $"Type  {expectedPhrase}  (exact) to unlock write execution:";

        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Loaded += (_, _) => ConfirmInputBox.Focus();
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        ExecuteButton.IsEnabled = string.Equals(ConfirmInputBox.Text.Trim(), _expectedPhrase, StringComparison.Ordinal);
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ExecuteButton.IsEnabled)
        {
            DialogResult = true;
            Close();
        }
    }

    private void OnExecuteClick(object sender, RoutedEventArgs e)
    {
        if (!ExecuteButton.IsEnabled)
            return;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
