
using System.Windows;

using UserControl = System.Windows.Controls.UserControl;

namespace MarvinsAIRARefactored.Pages;

public partial class DebugPage : UserControl
{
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
}
