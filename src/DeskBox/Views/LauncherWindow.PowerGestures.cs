using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskBox.Services;

namespace DeskBox.Views;

internal partial class LauncherWindow
{
    private const double PowerSwipeDistance = 48;
    private static readonly Brush PowerSwipeBackground = MakeBrush(255, 32, 45, 59);
    private static readonly Brush PowerSwipeBorder = MakeBrush(255, 141, 188, 222);
    private static readonly Brush PowerSwipeReadyBackground = MakeBrush(255, 20, 80, 73);
    private static readonly Brush PowerSwipeReadyBorder = MakeBrush(255, 137, 249, 216);
    private Button? _powerSwipeButton;
    private Point _powerSwipeOrigin;
    private DoubleAnimation? _powerSwipeExit;
    private bool _powerActionPending;

    private void BindPowerSwipe(Button button, string action, Func<Task> run)
    {
        button.ToolTip = $"{action}（按住上滑后松开）";
        AutomationProperties.SetName(button, action);
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (!_powerActionPending && button.CaptureMouse()) StartPowerSwipe(button, e.GetPosition(PanelRoot));
        };
        button.PreviewMouseMove += (_, e) =>
        {
            if (_powerSwipeButton == button && button.IsMouseCaptured)
                UpdatePowerSwipe(e.GetPosition(PanelRoot) - _powerSwipeOrigin);
        };
        button.LostMouseCapture += (_, _) =>
        {
            if (_powerSwipeButton == button && _powerSwipeExit is null) FinishPowerSwipe(confirmed: false);
        };
        button.PreviewMouseLeftButtonUp += async (_, e) =>
        {
            if (_powerSwipeButton != button || !button.IsMouseCaptured) return;
            e.Handled = true;
            var confirmed = UpdatePowerSwipe(e.GetPosition(PanelRoot) - _powerSwipeOrigin);
            FinishPowerSwipe(confirmed);
            button.ReleaseMouseCapture();
            if (confirmed) await RunPowerActionAsync(action, run);
        };
    }

    private void StartPowerSwipe(Button button, Point origin)
    {
        ResetPowerSwipe();
        _powerSwipeButton = button;
        _powerSwipeOrigin = origin;

        var bounds = button.TransformToAncestor(PanelRoot).TransformBounds(new Rect(button.RenderSize));
        var center = bounds.TopLeft + new Vector(bounds.Width / 2, bounds.Height / 2);
        PowerSwipeGuide.X1 = PowerSwipeGuide.X2 = center.X;
        PowerSwipeGuide.Y1 = center.Y;
        PowerSwipeGuide.Y2 = center.Y - PowerSwipeDistance;
        Canvas.SetLeft(PowerSwipeBadge, bounds.Left);
        Canvas.SetTop(PowerSwipeBadge, bounds.Top);
        PowerSwipeBadge.Width = bounds.Width;
        PowerSwipeBadge.Height = bounds.Height;
        PowerSwipeIcon.Width = PowerSwipeIcon.Height = bounds.Height * 20 / 36;
        PowerSwipeIcon.Source = (ImageSource)button.Content;
        button.Opacity = 0.35;
        UpdatePowerSwipe(default);
        PowerSwipeOverlay.Visibility = Visibility.Visible;
    }

    private bool UpdatePowerSwipe(Vector distance)
    {
        var ready = IsPowerSwipe(distance);
        PowerSwipeLift.Y = -Math.Clamp(-distance.Y, 0, PowerSwipeDistance);
        PowerSwipeBadge.Background = ready ? PowerSwipeReadyBackground : PowerSwipeBackground;
        PowerSwipeBadge.BorderBrush = ready ? PowerSwipeReadyBorder : PowerSwipeBorder;
        return ready;
    }

    private void FinishPowerSwipe(bool confirmed)
    {
        var offset = PowerSwipeLift.Y;
        if (!IsVisible || !SystemParameters.ClientAreaAnimation || (!confirmed && offset == 0))
        {
            ResetPowerSwipe();
            return;
        }

        var motion = new DoubleAnimation(offset, confirmed ? offset - 8 : 0,
            TimeSpan.FromMilliseconds(confirmed ? 120 : 180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        _powerSwipeExit = motion;
        motion.Completed += (_, _) =>
        {
            if (_powerSwipeExit == motion) ResetPowerSwipe();
        };
        PowerSwipeLift.BeginAnimation(TranslateTransform.YProperty, motion);
    }

    private void CancelPowerSwipe()
    {
        var button = _powerSwipeButton;
        ResetPowerSwipe();
        if (button?.IsMouseCaptured == true) button.ReleaseMouseCapture();
    }

    private void ResetPowerSwipe()
    {
        if (_powerSwipeButton is not { } button) return;
        _powerSwipeButton = null;
        _powerSwipeExit = null;
        PowerSwipeLift.BeginAnimation(TranslateTransform.YProperty, null);
        PowerSwipeOverlay.Visibility = Visibility.Collapsed;
        PowerSwipeIcon.Source = null;
        button.Opacity = 1;
    }

    internal static bool IsPowerSwipe(Vector distance) =>
        -distance.Y >= PowerSwipeDistance && -distance.Y >= Math.Abs(distance.X);

    private async Task RunPowerActionAsync(string action, Func<Task> run)
    {
        if (_powerActionPending) return;
        _powerActionPending = true;
        try
        {
            await run();
            if (IsVisible) Hide();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Warn($"Windows {action}失败：{ex.Message}");
            if (IsVisible) Interact(() => ShowEntryWarning($"无法让 Windows {action}。\n{ex.Message}"));
        }
        finally { _powerActionPending = false; }
    }
}
