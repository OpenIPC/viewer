using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OpenIPC.Viewer.App.Services;

// Coming back from the background on Android can leave the view half-arranged: the panels are all
// still there but drawn on top of one another, because the layout pass that should have placed them
// ran while the surface was being recreated under it. Nothing in the tree is dirty once that pass
// finishes, so Avalonia has no reason to lay it out again — the page stays broken until the user
// navigates away from it and back.
//
// The activity calls this on resume: mark the whole tree dirty and let one ordinary layout pass put
// it back together. Walking every visual is not cheap, but it happens once per resume, and the
// alternative is a screen the user has to escape from.
public static class LayoutRefresh
{
    public static void Request()
    {
        // Past the resume's own layout work — invalidating before it would just be overwritten.
        Dispatcher.UIThread.Post(RefreshNow, DispatcherPriority.Background);
    }

    private static void RefreshNow()
    {
        var view = Application.Current?.ApplicationLifetime switch
        {
            ISingleViewApplicationLifetime sv => sv.MainView as Visual,
            IClassicDesktopStyleApplicationLifetime desk => desk.MainWindow,
            _ => null,
        };
        if (view is null)
            return;

        // From the TopLevel rather than the page: overlay dialogs (the bottom sheets) hang off the
        // overlay layer, not off MainView, and they garble the same way.
        Invalidate(view is Control c ? TopLevel.GetTopLevel(c) ?? view : view);
    }

    private static void Invalidate(Visual visual)
    {
        if (visual is Layoutable layoutable)
        {
            layoutable.InvalidateMeasure();
            layoutable.InvalidateArrange();
        }
        visual.InvalidateVisual();

        foreach (var child in visual.GetVisualChildren())
            Invalidate(child);
    }
}
