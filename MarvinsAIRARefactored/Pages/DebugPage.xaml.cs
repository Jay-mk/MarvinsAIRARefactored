
using System.Globalization;
using System.Windows;

using MarvinsAIRARefactored.Components;
using MarvinsAIRARefactored.Windows;

using UserControl = System.Windows.Controls.UserControl;

namespace MarvinsAIRARefactored.Pages;

public partial class DebugPage : UserControl
{
	// the torque choices for a bench test; the cap in BenchMode still limits what is actually sent
	private static readonly float[] BenchAmplitudesNm = [ 0.5f, 1f, 1.5f, 2f ];

	private int _benchAmplitudeIndex = 1;

	private SyncMarkerWindow? _syncMarkerWindow = null;

	public DebugPage()
	{
		InitializeComponent();
	}

	private void RigLog_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var app = App.Instance!;

		if ( app.RigLogger.IsRunning )
		{
			app.RigLogger.Stop();

			RigLog_MairaButton.Label = "Start rig log";
		}
		else
		{
			app.RigLogger.Start();

			RigLog_MairaButton.Label = app.RigLogger.IsRunning ? "Stop rig log" : "Start rig log";
		}
	}

	private void BenchTest_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var benchMode = App.Instance!.BenchMode;

		if ( benchMode.State != BenchMode.BenchState.Idle )
		{
			return;
		}

		benchMode.SelectedTest = (BenchMode.TestType) ( ( (int) benchMode.SelectedTest + 1 ) % Enum.GetValues<BenchMode.TestType>().Length );

		BenchTest_MairaButton.Label = benchMode.SelectedTest switch
		{
			BenchMode.TestType.Step => "Test: step",
			BenchMode.TestType.Ramp => "Test: ramp to breakaway",
			BenchMode.TestType.CoastDown => "Test: coast-down",
			_ => "Test: sine sweep"
		};
	}

	private void BenchAmplitude_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var benchMode = App.Instance!.BenchMode;

		if ( benchMode.State != BenchMode.BenchState.Idle )
		{
			return;
		}

		_benchAmplitudeIndex = ( _benchAmplitudeIndex + 1 ) % BenchAmplitudesNm.Length;

		benchMode.AmplitudeNm = BenchAmplitudesNm[ _benchAmplitudeIndex ];

		BenchAmplitude_MairaButton.Label = string.Create( CultureInfo.InvariantCulture, $"Torque: {benchMode.AmplitudeNm:F1} Nm" );
	}

	private void BenchArm_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		var benchMode = App.Instance!.BenchMode;

		if ( benchMode.State == BenchMode.BenchState.Armed )
		{
			benchMode.Disarm();
		}
		else
		{
			benchMode.Arm();
		}
	}

	private void BenchStart_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		App.Instance!.BenchMode.Start();
	}

	private void BenchSuite_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		App.Instance!.BenchMode.RunSuite();
	}

	private void BenchSyncMarker_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		if ( _syncMarkerWindow != null )
		{
			_syncMarkerWindow.Close();

			return;
		}

		_syncMarkerWindow = new SyncMarkerWindow();

		_syncMarkerWindow.Closed += ( s, args ) =>
		{
			_syncMarkerWindow = null;

			BenchSyncMarker_MairaButton.Label = "Show video sync marker";
		};

		_syncMarkerWindow.Show();

		BenchSyncMarker_MairaButton.Label = "Hide video sync marker";
	}

	private void BenchAbort_MairaButton_Click( object sender, RoutedEventArgs e )
	{
		App.Instance!.BenchMode.Abort( "Abort button" );
	}

	/// <summary>Refreshes the bench mode buttons and status line; called from Debug.Tick while this page is showing.</summary>
	public void UpdateBenchModeSection()
	{
		var benchMode = App.Instance!.BenchMode;

		BenchArm_MairaButton.Label = ( benchMode.State == BenchMode.BenchState.Armed ) ? "Disarm" : "Arm";
		BenchArm_MairaButton.Disabled = ( benchMode.State != BenchMode.BenchState.Idle ) && ( benchMode.State != BenchMode.BenchState.Armed );
		BenchStart_MairaButton.Disabled = ( benchMode.State != BenchMode.BenchState.Armed );
		BenchSuite_MairaButton.Disabled = ( benchMode.State != BenchMode.BenchState.Armed );

		Bench_TextBlock.Text = benchMode.StatusText;
	}
}
