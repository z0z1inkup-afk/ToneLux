using EarTrumpet.Extensions;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace EarTrumpet.UI.Behaviors
{
    public static class MenuItemEx
    {
        // 与 App.xaml 中 ContextMenu / MenuItem 模板的布局留白保持一致（单位：DIP）。
        private const double ParentItemHorizontalInsetDip = 6.0; // MenuItem Border Margin(5) + 父容器 BorderThickness(1)
        private const double SubmenuShadowLeftDip = 10.0;
        private const double SubmenuShadowTopDip = 8.0;
        private const double SubmenuShadowRightDip = 10.0;
        private const double SubmenuShadowBottomDip = 12.0;
        private const double SubmenuOverlapDip = 2.0; // 可见边框微重叠，保持与原 HorizontalOffset="-6" 一致
        private const double SubmenuVerticalOffsetDip = -6.0;
        private const double ScreenEdgeMarginDip = 8.0;
        private const double DefaultMaxSubmenuWidthDip = 288.0;

        public static bool GetUseUnifiedSubmenuPlacement(DependencyObject obj) => (bool)obj.GetValue(UseUnifiedSubmenuPlacementProperty);
        public static void SetUseUnifiedSubmenuPlacement(DependencyObject obj, bool value) => obj.SetValue(UseUnifiedSubmenuPlacementProperty, value);

        public static readonly DependencyProperty UseUnifiedSubmenuPlacementProperty =
            DependencyProperty.RegisterAttached(
                "UseUnifiedSubmenuPlacement",
                typeof(bool),
                typeof(MenuItemEx),
                new PropertyMetadata(false, OnUseUnifiedSubmenuPlacementChanged));

        // 缓存在根 ContextMenu 上，确保同一次菜单打开期间所有二级菜单弹出方向一致。
        private static readonly DependencyProperty CachedOpenSubmenuLeftProperty =
            DependencyProperty.RegisterAttached(
                "CachedOpenSubmenuLeft",
                typeof(bool?),
                typeof(MenuItemEx),
                new PropertyMetadata(null));

        private static readonly DependencyProperty IsCloseHandlerAttachedProperty =
            DependencyProperty.RegisterAttached(
                "IsCloseHandlerAttached",
                typeof(bool),
                typeof(MenuItemEx),
                new PropertyMetadata(false));

        private static void OnUseUnifiedSubmenuPlacementChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is Popup popup))
            {
                return;
            }

            if ((bool)e.NewValue)
            {
                popup.Placement = PlacementMode.Custom;
                popup.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
                    PlaceSubmenuPopup(popup, popupSize, targetSize);
            }
            else
            {
                popup.CustomPopupPlacementCallback = null;
            }
        }

        private static CustomPopupPlacement[] PlaceSubmenuPopup(Popup popup, Size popupSize, Size targetSize)
        {
            var target = popup.PlacementTarget as FrameworkElement ?? VisualTreeHelper.GetParent(popup) as FrameworkElement;
            if (target == null || PresentationSource.FromVisual(target) == null)
            {
                return new[] { new CustomPopupPlacement(new Point(targetSize.Width, 0), PopupPrimaryAxis.Horizontal) };
            }

            double dpiX = target.DpiX();
            double dpiY = target.DpiY();
            double itemInsetPx = ParentItemHorizontalInsetDip * dpiX;
            double shadowLeftPx = SubmenuShadowLeftDip * dpiX;
            double shadowRightPx = SubmenuShadowRightDip * dpiX;
            double shadowTopPx = SubmenuShadowTopDip * dpiY;
            double shadowBottomPx = SubmenuShadowBottomDip * dpiY;
            double overlapPx = SubmenuOverlapDip * dpiX;
            double edgeMarginPx = ScreenEdgeMarginDip * dpiX;
            double edgeMarginYPx = ScreenEdgeMarginDip * dpiY;

            // RTL 布局下 WPF 的 CustomPopupPlacement 原点在右上角且 X 轴反向，使用镜像偏移处理。
            if (target.FlowDirection == FlowDirection.RightToLeft)
            {
                double rtlX = targetSize.Width + itemInsetPx - overlapPx - shadowRightPx;
                double rtlY = SubmenuVerticalOffsetDip * dpiY;
                return new[] { new CustomPopupPlacement(new Point(Math.Round(rtlX), Math.Round(rtlY)), PopupPrimaryAxis.Vertical) };
            }

            Point targetTopLeftPx = target.PointToScreen(new Point(0, 0));
            double mainVisibleLeftPx;
            double mainVisibleRightPx;
            if (!TryGetParentMenuVisibleBounds(target, dpiX, out mainVisibleLeftPx, out mainVisibleRightPx))
            {
                mainVisibleLeftPx = targetTopLeftPx.X - itemInsetPx;
                mainVisibleRightPx = targetTopLeftPx.X + targetSize.Width + itemInsetPx;
            }

            var screen = WinForms.Screen.FromPoint(new System.Drawing.Point(
                (int)Math.Round(targetTopLeftPx.X + targetSize.Width / 2.0),
                (int)Math.Round(targetTopLeftPx.Y + targetSize.Height / 2.0)));
            var workArea = screen.WorkingArea;

            double maxPopupWidthDip = (!double.IsNaN(popup.MaxWidth) && !double.IsInfinity(popup.MaxWidth))
                ? popup.MaxWidth
                : DefaultMaxSubmenuWidthDip;
            double currentVisibleWidthPx = Math.Max(0, popupSize.Width - shadowLeftPx - shadowRightPx);
            double maxVisibleWidthPx = Math.Max(0, maxPopupWidthDip * dpiX - shadowLeftPx - shadowRightPx);
            double neededVisibleWidthPx = Math.Max(currentVisibleWidthPx, maxVisibleWidthPx);

            double rightAvailablePx = (workArea.Right - edgeMarginPx) - (mainVisibleRightPx - overlapPx);
            double leftAvailablePx = (mainVisibleLeftPx + overlapPx) - (workArea.Left + edgeMarginPx);

            var menuItem = popup.TemplatedParent as MenuItem;
            var directParentItemsControl = FindParentItemsControl(menuItem);
            var rootMenu = FindRootContextMenu(menuItem);
            bool isTopLevelSubmenu = directParentItemsControl is ContextMenu;

            bool openLeft;
            if (rootMenu != null)
            {
                AttachCloseHandler(rootMenu);
                var cached = (bool?)rootMenu.GetValue(CachedOpenSubmenuLeftProperty);
                if (isTopLevelSubmenu)
                {
                    if (cached.HasValue)
                    {
                        openLeft = cached.Value;
                    }
                    else
                    {
                        openLeft = ChooseOpenLeft(rightAvailablePx, leftAvailablePx, neededVisibleWidthPx);
                        rootMenu.SetValue(CachedOpenSubmenuLeftProperty, openLeft);
                    }
                }
                else
                {
                    // 更深层级子菜单优先沿用主菜单方向；仅当该侧放不下当前菜单时才回弹到另一侧。
                    bool preferredLeft = cached ?? ChooseOpenLeft(rightAvailablePx, leftAvailablePx, neededVisibleWidthPx);
                    if (preferredLeft)
                    {
                        openLeft = leftAvailablePx >= currentVisibleWidthPx || leftAvailablePx >= rightAvailablePx;
                    }
                    else
                    {
                        openLeft = rightAvailablePx < currentVisibleWidthPx && leftAvailablePx > rightAvailablePx;
                    }
                }
            }
            else
            {
                openLeft = ChooseOpenLeft(rightAvailablePx, leftAvailablePx, neededVisibleWidthPx);
            }

            double x = openLeft
                ? (mainVisibleLeftPx + overlapPx + shadowRightPx - popupSize.Width - targetTopLeftPx.X)
                : (mainVisibleRightPx - overlapPx - shadowLeftPx - targetTopLeftPx.X);

            double screenY = targetTopLeftPx.Y + SubmenuVerticalOffsetDip * dpiY;
            double minScreenY = workArea.Top - shadowTopPx + edgeMarginYPx;
            double maxScreenY = workArea.Bottom - popupSize.Height + shadowBottomPx - edgeMarginYPx;
            if (maxScreenY >= minScreenY)
            {
                screenY = Math.Max(minScreenY, Math.Min(maxScreenY, screenY));
            }
            double y = screenY - targetTopLeftPx.Y;

            return new[] { new CustomPopupPlacement(new Point(Math.Round(x), Math.Round(y)), PopupPrimaryAxis.None) };
        }

        private static bool ChooseOpenLeft(double rightAvailablePx, double leftAvailablePx, double neededVisibleWidthPx)
        {
            if (rightAvailablePx >= neededVisibleWidthPx)
            {
                return false;
            }
            if (leftAvailablePx >= neededVisibleWidthPx)
            {
                return true;
            }
            // 极端窄屏下两侧都不足时，选择可用空间更大的一侧。
            return leftAvailablePx >= rightAvailablePx;
        }

        private static bool TryGetParentMenuVisibleBounds(FrameworkElement target, double dpiX, out double leftPx, out double rightPx)
        {
            DependencyObject current = VisualTreeHelper.GetParent(target);
            while (current != null)
            {
                if (current is ScrollViewer scrollViewer)
                {
                    if (VisualTreeHelper.GetParent(scrollViewer) is Border cardBorder && cardBorder.ActualWidth > 0)
                    {
                        Point p0 = cardBorder.PointToScreen(new Point(0, 0));
                        leftPx = p0.X;
                        rightPx = p0.X + cardBorder.ActualWidth * dpiX;
                        return true;
                    }
                }
                current = VisualTreeHelper.GetParent(current);
            }

            leftPx = 0;
            rightPx = 0;
            return false;
        }

        private static ItemsControl FindParentItemsControl(MenuItem item)
        {
            if (item == null)
            {
                return null;
            }

            var containerParent = ItemsControl.ItemsControlFromItemContainer(item);
            if (containerParent != null)
            {
                return containerParent;
            }

            DependencyObject current = VisualTreeHelper.GetParent(item);
            while (current != null)
            {
                if (current is ItemsControl itemsControl)
                {
                    return itemsControl;
                }
                if (current is Popup parentPopup)
                {
                    current = parentPopup.TemplatedParent ?? parentPopup.PlacementTarget ?? VisualTreeHelper.GetParent(parentPopup);
                    continue;
                }
                current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
            }
            return null;
        }

        private static ContextMenu FindRootContextMenu(MenuItem item)
        {
            ItemsControl current = item;
            while (current != null)
            {
                if (current is ContextMenu contextMenu)
                {
                    return contextMenu;
                }

                ItemsControl next = ItemsControl.ItemsControlFromItemContainer(current);
                if (next == null && current is MenuItem currentMenuItem)
                {
                    next = FindParentItemsControl(currentMenuItem);
                }
                if (next == current)
                {
                    break;
                }
                current = next;
            }
            return null;
        }

        private static void AttachCloseHandler(ContextMenu rootMenu)
        {
            if ((bool)rootMenu.GetValue(IsCloseHandlerAttachedProperty))
            {
                return;
            }

            rootMenu.SetValue(IsCloseHandlerAttachedProperty, true);
            rootMenu.Closed += (_, __) => rootMenu.ClearValue(CachedOpenSubmenuLeftProperty);
        }
    }
}
