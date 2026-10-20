using System.Diagnostics;
using System.Globalization;

using SharpDX.DirectInput;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// WheelTuner bench mode. Drives the wheel with a known test signal (torque steps, a slow ramp, a coast-down, a sine
/// sweep) while iRacing is NOT running, and records the result through the rig logger, so the rig can be
/// characterized hands-off through the exact signal path MAIRA uses when driving.
/// <para>RacingWheel.UpdatePlayout asks <see cref="IsActive"/> to keep force feedback running with no simulator
/// connected, then replaces its output with <see cref="Update"/> on every 360 Hz tick.</para>
/// <para>Safety: a test must be armed and then started (arming lapses after 30 s). The command is capped (2 Nm by
/// default, 3 Nm at most). A test ends with zero torque on Esc, on any joystick button, on the Abort button, on
/// wheel speed above a limit, on position beyond 90 % of the axis range, when the encoder stops answering, on any
/// exception, and when the app closes.</para>
/// </summary>
public class BenchMode
{
	public enum TestType
	{
		Step,
		Ramp,
		CoastDown,
		Sweep
	}

	public enum BenchState
	{
		Idle,
		Armed,
		Starting,
		Running,
		Finishing
	}

	// the command can never exceed this fraction of full scale, whatever the cap setting (0.3 is 3 Nm on a 10 Nm base)
	public const float HardMaxCommand = 0.3f;

	public const float DefaultCapNm = 2f;
	public const float DefaultAmplitudeNm = 1f;

	// abort limits, in normalized axis units (-1..1 across the steering axis range) per second and as a fraction of the range
	public const float DefaultSpeedLimit = 4f; // about 1800 degrees per second at a 900 degree range
	public const float PositionLimit = 0.9f;

	private const double ArmTimeoutSeconds = 30.0;
	private const double StartTimeoutSeconds = 3.0;
	private const int MaxInvalidEncoderTicks = 20;
	private const int SpeedWindowTicks = 5;

	// step test: a pulse out, a settle, a pulse back, a settle - repeated so the wheel ends near where it began
	private const double StepLeadInSeconds = 0.5;
	private const double StepPulseSeconds = 0.15;
	private const double StepSettleSeconds = 1.5;
	private const int StepCycleCount = 3;

	// ramp test: zero, then the command grows linearly to the amplitude; ends shortly after breakaway
	private const double RampLeadInSeconds = 1.0;
	private const double RampSeconds = 10.0;
	private const double RampHoldSeconds = 1.0;
	private const double RampAfterBreakawaySeconds = 0.3;
	private const float BreakawaySpeed = 0.02f;

	// coast-down test: spin up to a speed (or give up after a time), then zero torque and watch it slow down
	private const double CoastLeadInSeconds = 0.5;
	private const double CoastSpinUpMaxSeconds = 1.5;
	private const float CoastSpinUpSpeed = 1f; // about 450 degrees per second at a 900 degree range
	private const double CoastSeconds = 4.0;

	// sweep test: log chirp, with the amplitude scaled by (f / reference)^2 below the reference frequency because a
	// free inertia swings 1 / f^2 further at low frequency for the same torque
	private const double SweepLeadInSeconds = 1.0;
	private const double SweepSeconds = 20.0;
	private const double SweepStartHz = 1.0;
	private const double SweepEndHz = 50.0;
	private const double SweepAmplitudeReferenceHz = 4.0;

	// the suite: test and torque in Nm, run in this order with a pause between
	private const double SuiteGapSeconds = 3.0;

	private static readonly (TestType test, float amplitudeNm)[] SuiteTests =
	[
		( TestType.Step, 0.5f ),
		( TestType.Step, 1f ),
		( TestType.Step, 1.5f ),
		( TestType.Ramp, 1.5f ),
		( TestType.CoastDown, 1f ),
		( TestType.Sweep, 1f )
	];

	public BenchState State => (BenchState) _state;
	public bool IsActive => ( _state == (int) BenchState.Starting ) || ( _state == (int) BenchState.Running );
	public string StatusText => _statusText;

	/// <summary>True while a nonzero command is being sent; drives the video sync marker window.</summary>
	public bool TorqueActive => _torqueActive;

	// the settings below are chosen on the Debug page; they are read when a test starts
	public TestType SelectedTest { get; set; } = TestType.Step;
	public float AmplitudeNm { get; set; } = DefaultAmplitudeNm;
	public float CapNm { get; set; } = DefaultCapNm;
	public float SpeedLimit { get; set; } = DefaultSpeedLimit;

	private int _state = (int) BenchState.Idle;
	private volatile bool _abortRequested = false;
	private volatile string _abortReason = string.Empty;
	private volatile string _statusText = "Bench mode: idle";

	private bool _subscribedToInput = false;
	private volatile bool _torqueActive = false;

	private readonly System.Collections.Concurrent.ConcurrentQueue<(TestType test, float amplitudeNm)> _suiteQueue = new();
	private volatile bool _suiteCancelled = false;
	private int _suiteTotal = 0;
	private volatile string _suiteLabel = string.Empty;

	private long _armedTimestamp = 0;
	private long _startRequestedTimestamp = 0;

	// everything below belongs to the playout thread while a test runs; Start copies the settings in first
	private TestType _runTest;
	private float _runAmplitudeCommand;
	private float _runCapCommand;
	private float _runSpeedLimit;
	private float _runDirection;
	private long _runStartTimestamp;
	private int _invalidEncoderTicks;
	private readonly float[] _speedWindowPositions = new float[ SpeedWindowTicks ];
	private readonly long[] _speedWindowTimestamps = new long[ SpeedWindowTicks ];
	private int _speedWindowCount;
	private int _speedWindowNext;
	private float _speed;
	private bool _breakawayDetected;
	private double _breakawaySeconds;
	private bool _testDone;
	private bool _spinUpFinished;
	private double _spinUpFinishedSeconds;

	/// <summary>Arms the bench so a test can be started. Armed lapses after 30 seconds.</summary>
	public void Arm()
	{
		if ( Interlocked.CompareExchange( ref _state, (int) BenchState.Armed, (int) BenchState.Idle ) != (int) BenchState.Idle )
		{
			return;
		}

		var app = App.Instance!;

		_abortRequested = false;
		_armedTimestamp = Stopwatch.GetTimestamp();

		if ( !_subscribedToInput )
		{
			_subscribedToInput = true;

			app.DirectInput.OnInput += OnInput;
		}

		_statusText = "Bench mode: armed - press Start within 30 s. Esc or any wheel button aborts.";

		app.Logger.WriteLine( "[BenchMode] Armed" );
	}

	/// <summary>Drops back to idle if armed but not started.</summary>
	public void Disarm()
	{
		if ( Interlocked.CompareExchange( ref _state, (int) BenchState.Idle, (int) BenchState.Armed ) == (int) BenchState.Armed )
		{
			ReleaseInput();

			_statusText = "Bench mode: idle";
		}
	}

	/// <summary>Starts the selected test. Only works while armed. The test itself begins once the wheel is ready.</summary>
	public void Start()
	{
		var app = App.Instance!;

		if ( _state != (int) BenchState.Armed )
		{
			return;
		}

		if ( ( Stopwatch.GetTimestamp() - _armedTimestamp ) > (long) ( ArmTimeoutSeconds * Stopwatch.Frequency ) )
		{
			Disarm();

			_statusText = "Bench mode: arming timed out - arm again";

			return;
		}

		if ( app.Simulator.IsConnected )
		{
			Disarm();

			_statusText = "Bench mode: close iRacing first - bench mode runs only with no simulator connected";

			return;
		}

		_suiteQueue.Clear();
		_suiteCancelled = false;
		_suiteLabel = string.Empty;

		BeginTest( SelectedTest, AmplitudeNm );
	}

	/// <summary>
	/// Starts the whole test suite: steps at three sizes, a ramp, a coast-down and a sweep, one after another with a
	/// few seconds of zero torque between them. Only works while armed. Any abort cancels the rest of the suite.
	/// </summary>
	public void RunSuite()
	{
		var app = App.Instance!;

		if ( ( _state != (int) BenchState.Armed ) || ( ( Stopwatch.GetTimestamp() - _armedTimestamp ) > (long) ( ArmTimeoutSeconds * Stopwatch.Frequency ) ) )
		{
			if ( _state == (int) BenchState.Armed )
			{
				Disarm();

				_statusText = "Bench mode: arming timed out - arm again";
			}

			return;
		}

		if ( app.Simulator.IsConnected )
		{
			Disarm();

			_statusText = "Bench mode: close iRacing first - bench mode runs only with no simulator connected";

			return;
		}

		_suiteQueue.Clear();

		foreach ( var ( test, amplitudeNm ) in SuiteTests )
		{
			_suiteQueue.Enqueue( ( test, amplitudeNm ) );
		}

		_suiteTotal = SuiteTests.Length;
		_suiteCancelled = false;

		_suiteQueue.TryDequeue( out var first );

		_suiteLabel = $"suite 1/{_suiteTotal}, ";

		BeginTest( first.test, first.amplitudeNm );
	}

	/// <summary>
	/// Sets up one test and moves to Starting. The rig log is always started here, fresh, so every test has its own
	/// .csv and .json (a log that was started by hand is replaced).
	/// </summary>
	private void BeginTest( TestType test, float amplitudeNm )
	{
		var app = App.Instance!;

		var wheelForce = Math.Max( 0.1f, DataContext.DataContext.Instance.Settings.RacingWheelWheelForce );

		_runTest = test;
		_runSpeedLimit = Math.Max( 0.1f, SpeedLimit );
		_runCapCommand = Math.Min( HardMaxCommand, Math.Max( 0f, CapNm ) / wheelForce );
		_runAmplitudeCommand = Math.Min( _runCapCommand, Math.Max( 0f, amplitudeNm ) / wheelForce );

		_abortRequested = false;
		_abortReason = string.Empty;
		_startRequestedTimestamp = Stopwatch.GetTimestamp();

		_statusText = $"Bench mode: {_suiteLabel}waiting for the wheel";

		app.Logger.WriteLine( $"[BenchMode] Start requested: {_runTest}, amplitude {_runAmplitudeCommand:F3}, cap {_runCapCommand:F3}, wheel force {wheelForce:F1} Nm" );

		// every test gets its own log, started before the wheel moves; the marker column turns 1 when the test begins

		if ( app.RigLogger.IsRunning )
		{
			app.RigLogger.Stop();
		}

		app.RigLogger.Marker = 0;
		app.RigLogger.Annotation = string.Create( CultureInfo.InvariantCulture, $"bench {_runTest}, amplitude {amplitudeNm:F2} Nm ({_runAmplitudeCommand:F4} command), cap {_runCapCommand:F4} command, speed limit {_runSpeedLimit:F2}/s, {_suiteLabel.TrimEnd( ',', ' ' )}" );
		app.RigLogger.Start();

		Interlocked.Exchange( ref _state, (int) BenchState.Starting );

		// the 360 Hz playout timer only runs while a simulator or game bridge is connected, so start it ourselves

		app.PlayoutTimer.Suspend = false;
	}

	/// <summary>Stops whatever is happening. Safe to call from any thread and at any time.</summary>
	public void Abort( string reason )
	{
		var state = (BenchState) _state;

		if ( state == BenchState.Armed )
		{
			Disarm();

			_statusText = $"Bench mode: disarmed ({reason})";

			return;
		}

		if ( ( state == BenchState.Starting ) || ( state == BenchState.Running ) )
		{
			_abortReason = reason;
			_abortRequested = true;
		}

		// an abort also cancels the rest of a suite, including during the pause between two tests

		_suiteCancelled = true;
	}

	/// <summary>Called when the app closes: zero torque is guaranteed by the effect being shut down right after.</summary>
	public void Shutdown()
	{
		Abort( "app closing" );

		Interlocked.Exchange( ref _state, (int) BenchState.Idle );

		ReleaseInput();
	}

	/// <summary>
	/// Called from the 360 Hz playout thread on every tick while <see cref="IsActive"/>. Returns the normalized command
	/// (-1..1) to send to the wheel in place of the simulator signal. Returns 0 and ends the test on any problem.
	/// </summary>
	public float Update()
	{
		var app = App.Instance!;

		try
		{
			var now = Stopwatch.GetTimestamp();

			if ( _abortRequested )
			{
				Finish( $"aborted: {_abortReason}" );

				return 0f;
			}

			var encoderValid = app.DirectInput.TrySampleSteeringWheelAxis( out _, out var position );

			if ( _state == (int) BenchState.Starting )
			{
				return UpdateStarting( app, now, encoderValid, position );
			}

			if ( _state != (int) BenchState.Running )
			{
				return 0f;
			}

			// encoder health

			if ( !encoderValid )
			{
				if ( ++_invalidEncoderTicks > MaxInvalidEncoderTicks )
				{
					Finish( "aborted: the steering encoder stopped answering" );

					return 0f;
				}

				return 0f;
			}

			_invalidEncoderTicks = 0;

			UpdateSpeed( position, now );

			if ( MathF.Abs( _speed ) > _runSpeedLimit )
			{
				Finish( $"aborted: wheel speed {_speed:F2} over the limit {_runSpeedLimit:F2} per s" );

				return 0f;
			}

			if ( MathF.Abs( position ) > PositionLimit )
			{
				Finish( $"aborted: wheel position {position:F2} beyond +/-{PositionLimit:F2}" );

				return 0f;
			}

			var elapsedSeconds = ( now - _runStartTimestamp ) / (double) Stopwatch.Frequency;

			var command = _runTest switch
			{
				TestType.Step => StepCommand( elapsedSeconds ),
				TestType.Ramp => RampCommand( elapsedSeconds ),
				TestType.CoastDown => CoastCommand( elapsedSeconds ),
				_ => SweepCommand( elapsedSeconds )
			};

			if ( _testDone )
			{
				Finish( "completed" );

				return 0f;
			}

			_statusText = $"Bench mode: {_suiteLabel}{_runTest} running,{elapsedSeconds:F1} s, command {command:F3}, position {position:F2}, speed {_speed:F2}/s";

			command = Math.Clamp( command, -_runCapCommand, _runCapCommand );

			_torqueActive = command != 0f;

			return command;
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[BenchMode] Exception caught: {exception.Message.Trim()}" );

			Finish( $"aborted: exception ({exception.Message.Trim()})" );

			return 0f;
		}
	}

	private float UpdateStarting( App app, long now, bool encoderValid, float position )
	{
		if ( ( now - _startRequestedTimestamp ) > (long) ( StartTimeoutSeconds * Stopwatch.Frequency ) )
		{
			Finish( "aborted: the wheel's force feedback or encoder did not become ready" );

			return 0f;
		}

		if ( !encoderValid || !app.DirectInput.IsForceFeedbackReady )
		{
			return 0f;
		}

		if ( MathF.Abs( position ) > PositionLimit )
		{
			Finish( $"aborted: the wheel starts at {position:F2}, outside +/-{PositionLimit:F2} - centre it first" );

			return 0f;
		}

		// reset the run state

		_speedWindowCount = 0;
		_speedWindowNext = 0;
		_speed = 0f;
		_invalidEncoderTicks = 0;
		_breakawayDetected = false;
		_breakawaySeconds = 0.0;
		_spinUpFinished = false;
		_spinUpFinishedSeconds = 0.0;
		_testDone = false;

		// push toward the centre first, so the first move heads away from the end stops
		_runDirection = ( position > 0.05f ) ? -1f : 1f;

		// the log has been running since BeginTest; the marker column marks where the test itself begins

		app.RigLogger.Marker = 1;

		_runStartTimestamp = Stopwatch.GetTimestamp();

		Interlocked.Exchange( ref _state, (int) BenchState.Running );

		app.Logger.WriteLine( $"[BenchMode] Running {_runTest}" );

		return 0f;
	}

	private void UpdateSpeed( float position, long now )
	{
		_speedWindowPositions[ _speedWindowNext ] = position;
		_speedWindowTimestamps[ _speedWindowNext ] = now;

		_speedWindowNext = ( _speedWindowNext + 1 ) % SpeedWindowTicks;

		if ( _speedWindowCount < SpeedWindowTicks )
		{
			_speedWindowCount++;

			return;
		}

		// _speedWindowNext now points at the oldest entry

		var elapsedSeconds = ( now - _speedWindowTimestamps[ _speedWindowNext ] ) / (double) Stopwatch.Frequency;

		if ( elapsedSeconds > 0.0 )
		{
			_speed = (float) ( ( position - _speedWindowPositions[ _speedWindowNext ] ) / elapsedSeconds );
		}
	}

	private float StepCommand( double seconds )
	{
		var cycleSeconds = 2.0 * ( StepPulseSeconds + StepSettleSeconds );
		var cycleTime = seconds - StepLeadInSeconds;

		if ( cycleTime >= ( cycleSeconds * StepCycleCount ) )
		{
			_testDone = true;

			return 0f;
		}

		if ( cycleTime < 0.0 )
		{
			return 0f;
		}

		cycleTime %= cycleSeconds;

		if ( cycleTime < StepPulseSeconds )
		{
			return _runDirection * _runAmplitudeCommand;
		}

		if ( ( cycleTime >= ( StepPulseSeconds + StepSettleSeconds ) ) && ( cycleTime < ( ( 2.0 * StepPulseSeconds ) + StepSettleSeconds ) ) )
		{
			return -_runDirection * _runAmplitudeCommand;
		}

		return 0f;
	}

	private float RampCommand( double seconds )
	{
		var rampTime = seconds - RampLeadInSeconds;

		if ( rampTime < 0.0 )
		{
			return 0f;
		}

		if ( !_breakawayDetected && ( MathF.Abs( _speed ) > BreakawaySpeed ) )
		{
			_breakawayDetected = true;
			_breakawaySeconds = seconds;

			App.Instance!.Logger.WriteLine( $"[BenchMode] Breakaway at {seconds:F2} s, command about {( _runDirection * _runAmplitudeCommand * Math.Min( 1.0, rampTime / RampSeconds ) ):F4}" );
		}

		if ( _breakawayDetected )
		{
			if ( ( seconds - _breakawaySeconds ) >= RampAfterBreakawaySeconds )
			{
				_testDone = true;

				return 0f;
			}

			// keep the command where it was so the log shows the torque at breakaway and a little beyond
			return _runDirection * _runAmplitudeCommand * (float) Math.Min( 1.0, ( _breakawaySeconds - RampLeadInSeconds ) / RampSeconds );
		}

		if ( rampTime >= ( RampSeconds + RampHoldSeconds ) )
		{
			_testDone = true;

			return 0f;
		}

		return _runDirection * _runAmplitudeCommand * (float) Math.Min( 1.0, rampTime / RampSeconds );
	}

	private float CoastCommand( double seconds )
	{
		var spinUpTime = seconds - CoastLeadInSeconds;

		if ( spinUpTime < 0.0 )
		{
			return 0f;
		}

		if ( !_spinUpFinished )
		{
			var reachedSpeed = ( _speed * _runDirection ) >= CoastSpinUpSpeed;

			if ( reachedSpeed || ( spinUpTime >= CoastSpinUpMaxSeconds ) )
			{
				_spinUpFinished = true;
				_spinUpFinishedSeconds = seconds;
			}
			else
			{
				return _runDirection * _runAmplitudeCommand;
			}
		}

		if ( ( seconds - _spinUpFinishedSeconds ) >= CoastSeconds )
		{
			_testDone = true;
		}

		return 0f;
	}

	private float SweepCommand( double seconds )
	{
		var sweepTime = seconds - SweepLeadInSeconds;

		if ( sweepTime < 0.0 )
		{
			return 0f;
		}

		if ( sweepTime >= SweepSeconds )
		{
			_testDone = true;

			return 0f;
		}

		// f(t) = f0 * r^(t/T) with r = f1 / f0, so the phase is 2 pi f0 T / ln(r) * (r^(t/T) - 1)

		var ratio = SweepEndHz / SweepStartHz;
		var growth = Math.Pow( ratio, sweepTime / SweepSeconds );
		var frequencyHz = SweepStartHz * growth;
		var phase = 2.0 * Math.PI * SweepStartHz * SweepSeconds / Math.Log( ratio ) * ( growth - 1.0 );

		var scale = Math.Min( 1.0, Math.Pow( frequencyHz / SweepAmplitudeReferenceHz, 2.0 ) );

		return (float) ( _runAmplitudeCommand * scale * Math.Sin( phase ) );
	}

	private void Finish( string outcome )
	{
		var app = App.Instance!;

		app.Logger.WriteLine( $"[BenchMode] Finish: {outcome}" );

		_statusText = $"Bench mode: {_suiteLabel}{_runTest} {outcome}";

		// an audible cue, because the status line is only visible on the Debug page

		if ( outcome == "completed" )
		{
			System.Media.SystemSounds.Asterisk.Play();
		}
		else
		{
			System.Media.SystemSounds.Hand.Play();
		}

		_abortRequested = false;

		// the command is already zero this tick; the log is stopped off the playout thread because it waits for its writer
		// thread, and the state stays Finishing until that is done so a new run cannot start on a half-closed log

		Interlocked.Exchange( ref _state, (int) BenchState.Finishing );

		app.RigLogger.Marker = 0;

		_torqueActive = false;

		// anything but a clean finish cancels the rest of a suite

		if ( outcome != "completed" )
		{
			_suiteCancelled = true;
		}

		var nextInSuite = ( !_suiteCancelled && _suiteQueue.TryPeek( out _ ) );

		if ( !nextInSuite )
		{
			_suiteQueue.Clear();

			ReleaseInput();

			// let the playout timer go back to sleep (it only idles after a few seconds, long enough for the
			// racing wheel to shut the force feedback effect down), unless a simulator has connected in the meantime

			if ( !app.Simulator.IsConnected )
			{
				app.PlayoutTimer.Suspend = true;
			}
		}

		_ = Task.Run( () =>
		{
			try
			{
				app.RigLogger.Stop();
			}
			catch ( Exception exception )
			{
				app.Logger.WriteLine( $"[BenchMode] Log stop failed: {exception.Message.Trim()}" );
			}

			if ( nextInSuite )
			{
				ContinueSuite( app );
			}
			else
			{
				Interlocked.Exchange( ref _state, (int) BenchState.Idle );
			}
		} );
	}

	/// <summary>Waits a few seconds at zero torque, then starts the next test of the suite unless it was cancelled.</summary>
	private void ContinueSuite( App app )
	{
		try
		{
			var gapEnd = Stopwatch.GetTimestamp() + (long) ( SuiteGapSeconds * Stopwatch.Frequency );

			while ( !_suiteCancelled && ( Stopwatch.GetTimestamp() < gapEnd ) )
			{
				Thread.Sleep( 50 );
			}

			if ( !_suiteCancelled && _suiteQueue.TryDequeue( out var next ) )
			{
				_suiteLabel = $"suite {_suiteTotal - _suiteQueue.Count}/{_suiteTotal}, ";

				BeginTest( next.test, next.amplitudeNm );

				return;
			}
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[BenchMode] Suite continue failed: {exception.Message.Trim()}" );
		}

		// cancelled (or failed) during the pause: tidy up exactly as a normal finish does

		_suiteQueue.Clear();

		ReleaseInput();

		_statusText = "Bench mode: suite cancelled";

		if ( !app.Simulator.IsConnected )
		{
			app.PlayoutTimer.Suspend = true;
		}

		Interlocked.Exchange( ref _state, (int) BenchState.Idle );
	}

	private void ReleaseInput()
	{
		if ( _subscribedToInput )
		{
			_subscribedToInput = false;

			App.Instance!.DirectInput.OnInput -= OnInput;
		}
	}

	private void OnInput( string deviceName, Guid deviceGuid, int buttonNumber, bool isPressed )
	{
		if ( !isPressed )
		{
			return;
		}

		if ( deviceGuid == DirectInput.KeyboardGuid )
		{
			if ( buttonNumber == (int) Key.Escape )
			{
				Abort( "Esc pressed" );
			}
		}
		else
		{
			Abort( $"button {buttonNumber} pressed on {deviceName}" );
		}
	}
}
