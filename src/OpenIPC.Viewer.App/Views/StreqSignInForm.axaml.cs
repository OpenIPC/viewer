using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using OpenIPC.Viewer.App.ViewModels;

namespace OpenIPC.Viewer.App.Views;

public sealed partial class StreqSignInForm : UserControl
{
    private const int PairCodeLength = 8;

    private TextBox? _pairCodeBox;
    private bool _formatting;

    public StreqSignInForm()
    {
        AvaloniaXamlLoader.Load(this);
        _pairCodeBox = this.FindControl<TextBox>("PairCodeBox");
        if (_pairCodeBox is not null)
            _pairCodeBox.TextChanged += OnPairCodeChanged;
    }

    // Enter submits whichever form is on screen. Not decoration: a credential box that
    // ignores Enter is the most reliable way to make a working form feel broken. IsDefault
    // is not an option — in Settings this lives next to a dozen other sections, and a
    // default button fires from all of them.
    private void OnSubmitKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Enter || DataContext is not StreqSignInFormViewModel vm)
            return;

        if (vm.SubmitCommand.CanExecute(null))
            vm.SubmitCommand.Execute(null);
        e.Handled = true;
    }

    // The panel shows the code as K7M2-QP4T; typing it the same way whatever the case or
    // spacing costs nothing here. Done in the view rather than the view-model because the
    // caret has to follow the inserted dash, and only the box knows where the caret is.
    // A pasted streq://pair link is left alone: the parser reads the whole thing.
    private void OnPairCodeChanged(object? sender, TextChangedEventArgs e)
    {
        if (_formatting || _pairCodeBox is null)
            return;

        var text = _pairCodeBox.Text ?? "";
        if (text.Contains(':'))
            return;

        var formatted = Format(text);
        if (formatted == text)
            return;

        _formatting = true;
        try
        {
            _pairCodeBox.Text = formatted;
            _pairCodeBox.CaretIndex = formatted.Length;
        }
        finally { _formatting = false; }
    }

    private static string Format(string text)
    {
        var sb = new StringBuilder(PairCodeLength + 1);
        var count = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                continue;
            if (count == PairCodeLength)
                break;
            if (count == PairCodeLength / 2)
                sb.Append('-');
            sb.Append(char.ToUpperInvariant(c));
            count++;
        }
        return sb.ToString();
    }
}
