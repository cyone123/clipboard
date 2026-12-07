using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Clip;

internal sealed class ConfirmationDialog : ContentDialog
{
    private FrameworkElement? dialogBounds;
    internal ContentDialogButton DestructiveButton { get; init; }

    internal async Task<ContentDialogResult> ShowConfirmationAsync()
    {
        var root = (FrameworkElement)XamlRoot.Content;
        var layer = (Grid)root.FindName("ConfirmationLayer");
        if (layer.Children.Count != 0) return ContentDialogResult.None;

        // In-place placement keeps the panel and its input-catching backdrop in
        // the same visual tree, with the window content behind both.
        layer.Children.Add(this);
        layer.PointerPressed += DismissFromBackdrop;
        layer.Visibility = Visibility.Visible;
        try
        {
            return await ShowAsync(ContentDialogPlacement.InPlace);
        }
        finally
        {
            layer.PointerPressed -= DismissFromBackdrop;
            layer.Children.Remove(this);
            layer.Visibility = Visibility.Collapsed;
        }
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        dialogBounds = GetTemplateChild("BackgroundElement") as FrameworkElement;
        if (dialogBounds is not null) dialogBounds.TabFocusNavigation = KeyboardNavigationMode.Cycle;

        // Mirror only the command row. The native buttons keep their results and
        // keyboard behavior, including Escape and the default cancel action.
        if (GetTemplateChild("CommandSpace") is FrameworkElement commands)
            commands.FlowDirection = FlowDirection.RightToLeft;

        foreach (var name in new[] { "PrimaryButton", "SecondaryButton", "CloseButton" })
            if (GetTemplateChild(name) is Button button) button.FlowDirection = FlowDirection;

        var destructivePart = DestructiveButton switch
        {
            ContentDialogButton.Primary => "PrimaryButton",
            ContentDialogButton.Secondary => "SecondaryButton",
            _ => null
        };
        if (destructivePart is not null && GetTemplateChild(destructivePart) is Button destructive)
        {
            destructive.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("ms-appx:///UI/DestructiveButtonColors.xaml")
            });
            destructive.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        }
    }

    private void DismissFromBackdrop(object sender, PointerRoutedEventArgs e)
    {
        if (dialogBounds is null) return;
        var point = e.GetCurrentPoint(dialogBounds);
        var (x, y) = (point.Position.X, point.Position.Y);
        if (x >= 0 && x < dialogBounds.ActualWidth && y >= 0 && y < dialogBounds.ActualHeight) return;
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        Hide();
    }
}
