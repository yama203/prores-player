using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace ProResPlayer;

/// <summary>One libmpv instance. Video is drawn by <see cref="MpvView"/> through the render API (vo=libmpv).</summary>
public sealed class MpvPlayer : IDisposable
{
	private IntPtr _ctx;

	/// <summary>The mpv_handle, for creating the render context.</summary>
	internal IntPtr Handle => _ctx;
	private readonly Thread _eventThread;
	private volatile bool _stopping;

	public MpvPlayer()
	{
		_ctx = LibMpv.Create();
		if (_ctx == IntPtr.Zero)
			throw new InvalidOperationException("mpv_create failed");

		SetOption("vo", "libmpv");
		SetOption("hwdec", "auto-safe");
		SetOption("vd-lavc-threads", "0");
		SetOption("keep-open", "always");
		SetOption("idle", "yes");
		SetOption("hr-seek", "yes");
		SetOption("hr-seek-framedrop", "no");
		SetOption("pause", "yes");
		SetOption("osc", "no");
		SetOption("osd-level", "0");
		SetOption("input-default-bindings", "no");
		SetOption("terminal", "no");
		SetOption("audio-display", "no");
		SetOption("background-color", "#000000");
		SetOption("screenshot-format", "png");
		SetOption("screenshot-png-compression", "3");
		SetOption("screenshot-high-bit-depth", "yes");
		// GPU screenshots are blended onto the background (checkerboard); software ones keep alpha.
		SetOption("screenshot-sw", "yes");

		int err = LibMpv.Initialize(_ctx);
		if (err < 0)
			throw new InvalidOperationException("mpv_initialize failed: " + LibMpv.Error(err));

		// Properties the UI reads many times a second are pushed by mpv and cached here: a synchronous
		// get waits for mpv's core, which is busy while seeking, and that stalled the UI (and with it
		// the drawing mpv was waiting for) during scrubbing.
		foreach (var (name, format) in Observed)
			LibMpv.ObserveProperty(_ctx, 0, name, format);

		// The event queue must be drained or it fills up.
		_eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv events" };
		_eventThread.Start();
	}

	private void EventLoop()
	{
		while (!_stopping)
		{
			IntPtr ev = LibMpv.WaitEvent(_ctx, -1);
			if (ev == IntPtr.Zero)
				continue;
			int id = Marshal.ReadInt32(ev);
			if (id == LibMpv.EventShutdown)
				break;
			if (id == LibMpv.EventPropertyChange)
				OnPropertyChange(Marshal.ReadIntPtr(ev, 16));
		}
	}

	private static readonly (string Name, int Format)[] Observed =
	{
		("time-pos", LibMpv.FormatDouble), ("duration", LibMpv.FormatDouble),
		("container-fps", LibMpv.FormatDouble), ("estimated-vf-fps", LibMpv.FormatDouble),
		("ab-loop-a", LibMpv.FormatString), ("ab-loop-b", LibMpv.FormatString),
		("pause", LibMpv.FormatFlag), ("seeking", LibMpv.FormatFlag), ("eof-reached", LibMpv.FormatFlag),
		("path", LibMpv.FormatString), ("video-params/dw", LibMpv.FormatString),
	};

	// name -> value as mpv's string form, or null when unavailable
	private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _cache = new();

	private void OnPropertyChange(IntPtr prop)
	{
		if (prop == IntPtr.Zero)
			return;
		string? name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(prop, 0));
		if (name == null)
			return;
		int format = Marshal.ReadInt32(prop, 8);
		IntPtr data = Marshal.ReadIntPtr(prop, 16);
		string? value = null;
		if (data != IntPtr.Zero)
		{
			value = format switch
			{
				LibMpv.FormatDouble => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data)).ToString("R", CultureInfo.InvariantCulture),
				LibMpv.FormatFlag => Marshal.ReadInt32(data) != 0 ? "yes" : "no",
				LibMpv.FormatString => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data)),
				_ => null,
			};
		}
		_cache[name] = value;
	}	// MPV_EVENT_PLAYBACK_RESTART: a seek has finished

	public int SetOption(string name, string value) => LibMpv.SetOptionString(_ctx, name, value);

	public int Set(string name, string value)
	{
		int r = LibMpv.SetPropertyString(_ctx, name, value);
		// Reads right after a set must see it, before mpv's change notification arrives.
		if (r >= 0 && Observed.Any(o => o.Name == name))
			_cache[name] = value;
		return r;
	}

	public int Set(string name, double value) => Set(name, value.ToString("R", CultureInfo.InvariantCulture));

	public string? Get(string name)
	{
		if (_ctx == IntPtr.Zero)
			return null;
		if (_cache.TryGetValue(name, out string? cached))
			return cached;
		IntPtr p = LibMpv.GetPropertyString(_ctx, name);
		if (p == IntPtr.Zero)
			return null;
		try { return LibMpv.PtrToUtf8(p); }
		finally { LibMpv.Free(p); }
	}

	public double? GetDouble(string name)
	{
		string? s = Get(name);
		return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
	}

	public int Command(params string[] args)
	{
		var ptrs = new IntPtr[args.Length + 1];
		try
		{
			for (int i = 0; i < args.Length; i++)
				ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
			return LibMpv.Command(_ctx, ptrs);
		}
		finally
		{
			for (int i = 0; i < args.Length; i++)
				Marshal.FreeCoTaskMem(ptrs[i]);
		}
	}

	// ---- convenience -------------------------------------------------------------------------

	/// <summary>Like <see cref="Command"/> but returns at once (seeks must not wait for a busy core).</summary>
	public int CommandAsync(params string[] args)
	{
		var ptrs = new IntPtr[args.Length + 1];
		try
		{
			for (int i = 0; i < args.Length; i++)
				ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
			return LibMpv.CommandAsync(_ctx, 0, ptrs);
		}
		finally
		{
			for (int i = 0; i < args.Length; i++)
				Marshal.FreeCoTaskMem(ptrs[i]);
		}
	}

	public void Load(string path)
	{
		// The cached values belong to the previous file.
		foreach (var key in new[] { "path", "video-params/dw", "duration", "time-pos" })
			_cache[key] = null;
		Command("loadfile", path, "replace");
	}

	public bool HasFile => !string.IsNullOrEmpty(Get("path"));

	public string? Path => Get("path");

	public bool Paused
	{
		get => Get("pause") == "yes";
		set => Set("pause", value ? "yes" : "no");
	}

	public double Time => GetDouble("time-pos") ?? 0;

	public double Duration => GetDouble("duration") ?? 0;

	public double Fps => GetDouble("container-fps") ?? GetDouble("estimated-vf-fps") ?? 0;

	public void SeekAbsolute(double seconds) => CommandAsync("seek", seconds.ToString("R", CultureInfo.InvariantCulture), "absolute+exact");

	/// <summary>Fast seek for scrubbing: keyframe-only (every frame for ProRes, nearest GOP start for H.264).</summary>
	public void SeekScrub(double seconds) => CommandAsync("seek", seconds.ToString("R", CultureInfo.InvariantCulture), "absolute+keyframes");

	public void SeekRelative(double seconds) => CommandAsync("seek", seconds.ToString("R", CultureInfo.InvariantCulture), "relative+exact");

	/// <summary>Writes the current frame at source resolution (no OSD) to a PNG. Synchronous.</summary>
	public bool Screenshot(string path, bool highBitDepth = true)
	{
		Set("screenshot-high-bit-depth", highBitDepth ? "yes" : "no");
		return Command("screenshot-to-file", path, "video") >= 0 && File.Exists(path);
	}

	public void FrameStep() => Command("frame-step");

	public void FrameBackStep() => Command("frame-back-step");

	public void Dispose()
	{
		if (_ctx == IntPtr.Zero)
			return;
		_stopping = true;
		LibMpv.Wakeup(_ctx);
		_eventThread.Join(2000);
		LibMpv.TerminateDestroy(_ctx);
		_ctx = IntPtr.Zero;
	}
}
