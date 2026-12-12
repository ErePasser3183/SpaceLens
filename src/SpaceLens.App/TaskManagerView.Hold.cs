using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace SpaceLens.App;

public partial class TaskManagerView
{
    private Window? heldWindow;
    private readonly DispatcherTimer holdGuard = new() { Interval = TimeSpan.FromMilliseconds(125) };

    private bool CanHoldTaskView()
    {
        if (!active || snapshot is null || TaskSearch.IsKeyboardFocusWithin || TaskMetric.IsKeyboardFocusWithin ||
            GrowthWindow.IsKeyboardFocusWithin || TaskMetric.IsDropDownOpen || GrowthWindow.IsDropDownOpen) return false;
        return Keyboard.FocusedElement is Button { Name: "TaskModeButton" } ||
            Keyboard.FocusedElement is not (TextBoxBase or PasswordBox or ComboBox or ButtonBase or MenuItem or System.Windows.Controls.ContextMenu);
    }

    private void HoldTaskView(Window owner)
    {
        // Only presentation is frozen. The sampler and working-set history keep running.
        heldWindow = owner;
        owner.PreviewKeyUp += HeldKeyUp;
        owner.Deactivated += HeldWindowDeactivated;
        holdGuard.Start();
        UpdateRefreshState();
    }

    private void HeldKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) ReleaseTaskView();
    }

    private void HeldWindowDeactivated(object? sender, EventArgs e) => ReleaseTaskView();

    private void VerifyHeldKey(object? sender, EventArgs e)
    {
        // Popups may consume KeyUp or move it to a different presentation source.
        if (heldWindow?.IsActive != true || !Keyboard.IsKeyDown(Key.Space) || !CanHoldTaskView()) ReleaseTaskView();
    }

    private void ReleaseTaskView()
    {
        if (heldWindow is not { } owner) return;
        holdGuard.Stop();
        owner.PreviewKeyUp -= HeldKeyUp;
        owner.Deactivated -= HeldWindowDeactivated;
        heldWindow = null;
        if (active) Present();
        UpdateRefreshState();
    }
}
