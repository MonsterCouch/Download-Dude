using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DownloadDude.App.Controls;

/// <summary>
/// Draggable column header divider with native horizontal resize cursor and double-click auto-fit.
/// </summary>
public sealed class ColumnResizeGrip : Grid
{
    private static readonly SolidColorBrush NormalLineBrush = new(Color.FromArgb(70, 148, 163, 184));
    private static readonly SolidColorBrush HoverLineBrush = new(Color.FromArgb(255, 14, 165, 233));

    private readonly Border _line;

    public event Action<double>? ResizeDelta;
    public event Action? AutoFitRequested;

    public ColumnResizeGrip()
    {
        Width = 10;
        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)); // transparent hit target
        ManipulationMode = ManipulationModes.TranslateX;
        VerticalAlignment = VerticalAlignment.Stretch;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        _line = new Border
        {
            Width = 1.5,
            Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = NormalLineBrush,
            CornerRadius = new CornerRadius(1)
        };
        Children.Add(_line);

        PointerEntered += (_, _) => _line.Background = HoverLineBrush;
        PointerExited += (_, _) => _line.Background = NormalLineBrush;
        ManipulationDelta += (_, e) => ResizeDelta?.Invoke(e.Delta.Translation.X);
        DoubleTapped += (_, _) => AutoFitRequested?.Invoke();
    }
}
