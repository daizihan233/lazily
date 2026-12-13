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
        /// <summary>
        /// Enabled on a control that is always in the tree (a sibling of the collapsed log),
        /// which then locates its ScrollViewer sibling. Anchoring on the ScrollViewer itself
        /// does not work: a collapsed element never raises Loaded, so the handler installed
        /// there never ran and the log never followed.
        /// </summary>
        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(AutoScrollToEndBehavior),
                new PropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(FrameworkElement element)
        {
            return (bool)element.GetValue(IsEnabledProperty);
        }

        public static void SetIsEnabled(FrameworkElement element, bool value)
        {
            element.SetValue(IsEnabledProperty, value);
        }

        // A few pixels of slack: the offset never lands exactly on the extent.
        private const double BottomThreshold = 8;

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FrameworkElement anchor)
                return;

            anchor.Loaded -= Anchor_Loaded;
            if (e.NewValue is true)
                anchor.Loaded += Anchor_Loaded;
        }

        private static void Anchor_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement anchor)
                return;

            // The log lives next to the anchor in the same panel, not inside it.
            var viewer = FindSiblingLog(anchor);
            if (viewer == null)
                return;
            var text = FindDescendant<TextBlock>(viewer);
            if (text == null)
                return;

            // Opening a log that already has lines should show its end: ScrollableHeight is 0
            // before the first layout, so the first update scrolls unconditionally.
            var hasScrolledOnce = false;

            var token = text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            {
                var wasAtBottom = !hasScrolledOnce ||
                    viewer.ScrollableHeight - viewer.VerticalOffset <= BottomThreshold;
                if (!wasAtBottom)
                    return;
                hasScrolledOnce = true;
                // After layout: the extent only grows once the new text has been measured.
                viewer.DispatcherQueue.TryEnqueue(() =>
                    viewer.ChangeView(null, viewer.ScrollableHeight, null, true));
            });

            // The anchor loads while the log is still collapsed, so its extent is 0 and the first
            // scroll above lands on nothing. Becoming visible changes the size once, and that is
            // the moment the existing lines finally have a height to scroll through.
            var wasVisible = false;
            viewer.SizeChanged += (_, _) =>
            {
                // Only the transition into view, not every resize: re-scrolling on a later
                // resize would pull the user back out of the lines they scrolled up to read.
                var isVisible = viewer.Visibility == Visibility.Visible && viewer.ScrollableHeight > 0;
                if (isVisible && !wasVisible)
                    viewer.DispatcherQueue.TryEnqueue(() =>
                        viewer.ChangeView(null, viewer.ScrollableHeight, null, true));
                wasVisible = isVisible;
            };

            text.Unloaded += (_, _) => text.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
        }

        /// <summary>
        /// Finds the log ScrollViewer by walking up to the nearest panel that contains one.
        /// Sibling order is not relied on: the anchor only has to be in the same container as
        /// the log, which is true for the progress line and its log in one StackPanel.
        /// </summary>
        private static ScrollViewer FindSiblingLog(FrameworkElement anchor)
        {
            var current = VisualTreeHelper.GetParent(anchor);
            for (var depth = 0; current != null && depth < 6; depth++, current = VisualTreeHelper.GetParent(current))
            {
                if (current is not Panel panel)
                    continue;
                foreach (var child in panel.Children)
                    if (child is ScrollViewer viewer)
                        return viewer;
                var nested = FindDescendant<ScrollViewer>(current as DependencyObject);
                if (nested != null)
                    return nested;
            }
            return null;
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
