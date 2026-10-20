using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MarvinsAIRARefactored.Windows;

/// <summary>
/// WheelTuner video sync marker: a small always-on-top block that is white while bench mode is commanding torque and
/// black otherwise. Film it in the same frame as the rim; the frame where it turns white is the command moment (less
/// the monitor's own display delay). Drag it anywhere; double-click or the Debug page button closes it.
/// </summary>
public class SyncMarkerWindow : Window
{
	private readonly SolidColorBrush _brush = new( Colors.Black );

	private bool _isWhite = false;

	public SyncMarkerWindow()
	{
		Title = "WheelTuner sync marker";
		Width = 240;
		Height = 240;
		WindowStyle = WindowStyle.None;
		ResizeMode = ResizeMode.NoResize;
		ShowInTaskbar = false;
		Topmost = true;
		Background = _brush;

		MouseLeftButtonDown += ( s, e ) =>
		{
			if ( e.ClickCount == 2 )
			{
				Close();
			}
			else
			{
				DragMove();
			}
		};

		Loaded += ( s, e ) => CompositionTarget.Rendering += OnRendering;
		Closed += ( s, e ) => CompositionTarget.Rendering -= OnRendering;
	}

	private void OnRendering( object? sender, EventArgs e )
	{
		var shouldBeWhite = App.Instance!.BenchMode.TorqueActive;

		if ( shouldBeWhite != _isWhite )
		{
			_isWhite = shouldBeWhite;

			_brush.Color = _isWhite ? Colors.White : Colors.Black;
		}
	}
}
