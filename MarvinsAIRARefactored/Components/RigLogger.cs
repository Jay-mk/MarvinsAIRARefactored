using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace MarvinsAIRARefactored.Components;

/// <summary>
/// WheelTuner rig logger. Records, on every 360 Hz playout tick, the force command sent to the wheel next to the
/// steering encoder reading taken on the same tick, so command and motion share one clock. That pairing is what
/// the rig characterization (inertia, damping, friction, delay, torque gain) is fitted from.
/// <para>The playout thread only copies a small struct into a ring buffer; a background thread formats and writes
/// the CSV, so disk speed can never delay a force update. If the writer ever falls behind a full ring, rows are
/// dropped and counted rather than blocking.</para>
/// <para>Each run writes two files into Documents\MAIRA\WheelTuner: a .csv of the samples and a .json of the
/// settings in force and the encoder axis, so a log can be analysed later without remembering how it was made.</para>
/// </summary>
public class RigLogger
{
	// 65536 rows is about 3 minutes at 360 Hz; the writer drains every 50 ms so the ring normally sits near empty
	private const int RingCapacity = 1 << 16;
	private const int RingMask = RingCapacity - 1;
	private const int WriterSleepMilliseconds = 50;

	private struct Row
	{
		public long Timestamp;
		public float Command;
		public int CommandCounts;
		public int EncoderRaw;
		public float EncoderNormalized;
		public bool EncoderValid;
		public float TelemetryAngleRadians;
		public float SimTorqueNm;
		public int Marker;
	}

	public static readonly string LogFolder = Path.Combine( App.DocumentsFolder, "WheelTuner" );

	public bool IsRunning => _isRunning;
	public long RowCount => Interlocked.Read( ref _rowCount );
	public long DroppedRowCount => Interlocked.Read( ref _droppedRowCount );
	public string FilePath => _filePath;

	/// <summary>Free text written to the metadata's "test" field; bench mode sets it before Start.</summary>
	public string Annotation { get; set; } = string.Empty;

	/// <summary>Written to the "marker" column of every row: 0 normally, 1 while a bench test is running. Doubles as the sync mark.</summary>
	public int Marker { get => _marker; set => _marker = value; }

	private readonly Row[] _ring = new Row[ RingCapacity ];

	private long _head; // next slot to write, advanced by the playout thread only
	private long _tail; // next slot to read, advanced by the writer thread only
	private long _rowCount;
	private long _droppedRowCount;

	private volatile bool _isRunning = false;
	private volatile int _marker = 0;

	private Thread? _writerThread = null;
	private long _startTimestamp = 0;
	private DateTime _startedLocal = DateTime.MinValue;
	private string _filePath = string.Empty;
	private string _metadataPath = string.Empty;

	/// <summary>Starts a new run. Does nothing if one is already running.</summary>
	public void Start()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[RigLogger] Start >>>" );

		if ( _isRunning )
		{
			app.Logger.WriteLine( "[RigLogger] Already running" );

			return;
		}

		try
		{
			Directory.CreateDirectory( LogFolder );

			var runName = DateTime.Now.ToString( "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture ) + "-rig";

			_filePath = Path.Combine( LogFolder, runName + ".csv" );
			_metadataPath = Path.Combine( LogFolder, runName + ".json" );

			Volatile.Write( ref _head, 0 );
			Volatile.Write( ref _tail, 0 );
			Interlocked.Exchange( ref _rowCount, 0 );
			Interlocked.Exchange( ref _droppedRowCount, 0 );

			_startTimestamp = Stopwatch.GetTimestamp();
			_startedLocal = DateTime.Now;

			WriteMetadata( finished: false );

			_isRunning = true;

			_writerThread = new Thread( WriterLoop )
			{
				Name = "RigLoggerWriter",
				IsBackground = true
			};

			_writerThread.Start();

			app.Logger.WriteLine( $"[RigLogger] Writing {_filePath}" );
		}
		catch ( Exception exception )
		{
			_isRunning = false;

			app.Logger.WriteLine( $"[RigLogger] Start failed: {exception.Message.Trim()}" );
		}

		app.Logger.WriteLine( "[RigLogger] <<< Start" );
	}

	/// <summary>Stops the run, waits for the writer to drain the ring, and finalizes the metadata file.</summary>
	public void Stop()
	{
		var app = App.Instance!;

		app.Logger.WriteLine( "[RigLogger] Stop >>>" );

		// the writer clears _isRunning itself if it fails, so also check for the thread to still finalize that run

		if ( !_isRunning && ( _writerThread == null ) )
		{
			return;
		}

		_isRunning = false;

		_writerThread?.Join();
		_writerThread = null;

		try
		{
			WriteMetadata( finished: true );
		}
		catch ( Exception exception )
		{
			app.Logger.WriteLine( $"[RigLogger] Metadata write failed: {exception.Message.Trim()}" );
		}

		app.Logger.WriteLine( $"[RigLogger] Wrote {RowCount} rows, dropped {DroppedRowCount}" );
		app.Logger.WriteLine( "[RigLogger] <<< Stop" );
	}

	/// <summary>
	/// Called from the 360 Hz playout thread with the command that is about to be sent to the wheel. Samples the
	/// encoder on the same tick. Cheap when stopped (one volatile read) and allocation-free when running.
	/// </summary>
	/// <param name="command">The normalized command (-1..1) passed to the force feedback effect.</param>
	/// <param name="simTorqueNm">The simulator's raw steering torque for this tick, 0 when not live.</param>
	/// <param name="telemetryAngleRadians">The simulator's steering angle (60 Hz), 0 when not live.</param>
	public void RecordTick( DirectInput directInput, float command, float simTorqueNm, float telemetryAngleRadians )
	{
		if ( !_isRunning )
		{
			return;
		}

		var head = Volatile.Read( ref _head );

		if ( head - Volatile.Read( ref _tail ) >= RingCapacity )
		{
			Interlocked.Increment( ref _droppedRowCount );

			return;
		}

		var encoderValid = directInput.TrySampleSteeringWheelAxis( out var encoderRaw, out var encoderNormalized );

		ref var row = ref _ring[ head & RingMask ];

		row.Timestamp = Stopwatch.GetTimestamp();
		row.Command = command;
		row.CommandCounts = (int) Math.Clamp( command * DirectInput.DI_FFNOMINALMAX, -DirectInput.DI_FFNOMINALMAX, DirectInput.DI_FFNOMINALMAX );
		row.EncoderRaw = encoderRaw;
		row.EncoderNormalized = encoderNormalized;
		row.EncoderValid = encoderValid;
		row.TelemetryAngleRadians = telemetryAngleRadians;
		row.SimTorqueNm = simTorqueNm;
		row.Marker = _marker;

		Volatile.Write( ref _head, head + 1 );
	}

	private void WriterLoop()
	{
		var app = App.Instance!;

		try
		{
			using var writer = new StreamWriter( _filePath, append: false, new UTF8Encoding( false ), bufferSize: 1 << 16 );

			writer.WriteLine( "time_s,command,command_counts,encoder_raw,encoder_norm,encoder_ok,telemetry_angle_rad,sim_torque_nm,marker" );

			var line = new StringBuilder( 160 );
			var ticksToSeconds = 1.0 / Stopwatch.Frequency;

			while ( true )
			{
				var head = Volatile.Read( ref _head );
				var tail = Volatile.Read( ref _tail );

				if ( tail == head )
				{
					if ( !_isRunning )
					{
						break;
					}

					Thread.Sleep( WriterSleepMilliseconds );

					continue;
				}

				while ( tail < head )
				{
					var row = _ring[ tail & RingMask ];

					line.Clear();

					line.Append( ( ( row.Timestamp - _startTimestamp ) * ticksToSeconds ).ToString( "F6", CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.Command.ToString( "F6", CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.CommandCounts.ToString( CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.EncoderRaw.ToString( CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.EncoderNormalized.ToString( "F7", CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.EncoderValid ? '1' : '0' ).Append( ',' );
					line.Append( row.TelemetryAngleRadians.ToString( "F5", CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.SimTorqueNm.ToString( "F4", CultureInfo.InvariantCulture ) ).Append( ',' );
					line.Append( row.Marker.ToString( CultureInfo.InvariantCulture ) );

					writer.WriteLine( line );

					tail++;
				}

				Volatile.Write( ref _tail, tail );

				Interlocked.Exchange( ref _rowCount, tail );
			}

			writer.Flush();
		}
		catch ( Exception exception )
		{
			_isRunning = false;

			app.Logger.WriteLine( $"[RigLogger] Writer failed: {exception.Message.Trim()}" );
		}
	}

	private void WriteMetadata( bool finished )
	{
		var app = App.Instance!;
		var settings = DataContext.DataContext.Instance.Settings;

		var hasAxisInfo = app.DirectInput.TryGetSteeringAxisInfo( out var productName, out var axisMinimum, out var axisMaximum );

		var metadata = new Dictionary<string, object?>
		{
			[ "file" ] = Path.GetFileName( _filePath ),
			[ "started" ] = _startedLocal.ToString( "o", CultureInfo.InvariantCulture ),
			[ "finished" ] = finished,
			[ "rows" ] = RowCount,
			[ "dropped_rows" ] = DroppedRowCount,
			[ "tick_rate_hz" ] = PlayoutTimer.TickRateHz,
			[ "stopwatch_frequency" ] = Stopwatch.Frequency,
			[ "app_version" ] = typeof( RigLogger ).Assembly.GetName().Version?.ToString(),
			[ "steering_device" ] = hasAxisInfo ? productName : null,
			[ "encoder_axis_min" ] = hasAxisInfo ? axisMinimum : null,
			[ "encoder_axis_max" ] = hasAxisInfo ? axisMaximum : null,
			[ "wheel_force_nm" ] = settings.RacingWheelWheelForce,
			[ "max_force_nm" ] = settings.RacingWheelMaxForce,
			[ "strength" ] = settings.RacingWheelStrength,
			[ "ffb_graph" ] = settings.RacingWheelSelectedFFBGraphName,
			[ "command_counts_full_scale" ] = DirectInput.DI_FFNOMINALMAX,
			[ "test" ] = Annotation,
			// fill these in by hand after the run: SimPro slider values, rim mass (kg) and diameter (mm), and
			// what the test was
			[ "notes" ] = string.Empty
		};

		File.WriteAllText( _metadataPath, JsonSerializer.Serialize( metadata, new JsonSerializerOptions { WriteIndented = true } ) );
	}
}
