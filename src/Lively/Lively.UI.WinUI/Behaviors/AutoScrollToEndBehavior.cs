using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;

namespace Lively.UI.WinUI.Behaviors
{
    /// <summary>
    /// Keeps a log ScrollViewer pinned to the newest line, without fighting the user.
    ///
    /// A TextBlock inside a ScrollViewer grows downward while the viewport stays put, so a long
    /// import log scrolls itself out of sight: the user sees the opening lines and never the
    /// current step. WinUI has no "stick to end" property.
    ///
    /// The rule is the one terminals use: follow new output only while the view is already at the
    /// bottom. Scrolling up to read something earlier then stays put instead of being yanked back.
    /// </summary>
    public static class AutoScrollToEndBehavior
    {
        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(AutoScrollToEndBehavior),
                new PropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(ScrollViewer element)
        {
            return (bool)element.GetValue(IsEnabledProperty);
        }

        public static void SetIsEnabled(ScrollViewer element, bool value)
        {
            element.SetValue(IsEnabledProperty, value);
        }

        // A few pixels of slack: the offset never lands exactly on the extent.
        private const double BottomThreshold = 8;

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ScrollViewer viewer)
                return;

            viewer.Loaded -= Viewer_Loaded;
            if (e.NewValue is true)
                viewer.Loaded += Viewer_Loaded;
        }

        private static void Viewer_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not ScrollViewer viewer)
                return;

            // The log TextBlock only exists once the template is applied, so it is looked up here
            // rather than assumed at parse time.
            var text = FindDescendant<TextBlock>(viewer);
            if (text == null)
                return;

            // Opening a log that already contains lines should show its end, not its beginning:
            // ScrollableHeight is 0 before the first layout, so the first update is forced.
            var hasScrolledOnce = false;

            var token = 0L;
            token = text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            {
                // Judge "was the user at the bottom" against the position from *before* the new
                // text grew the extent, which is why the scroll happens on the next tick.
                var wasAtBottom = !hasScrolledOnce ||
                    viewer.ScrollableHeight - viewer.VerticalOffset <= BottomThreshold;
                if (!wasAtBottom)
                    return;
                hasScrolledOnce = true;
                viewer.DispatcherQueue.TryEnqueue(() =>
                    viewer.ChangeView(null, viewer.ScrollableHeight, null, true));
            });

            viewer.Unloaded += (_, _) =>
            {
                text.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
            };
        }

        private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                    return match;
                var nested = FindDescendant<T>(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }
    }
}
