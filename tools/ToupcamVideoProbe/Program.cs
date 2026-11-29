using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using TianWen.DAL;
using ToupTek.SDK;

namespace ToupcamVideoProbe;

/// <summary>
/// Drives a ToupTek camera's video through the DAL members, as TianWen's video loop does, and says
/// whether it holds the rate, loses nothing, surfaces a stall as an error, and leaves single exposures
/// working. See the csproj for how to run it.
/// </summary>
internal static class Program
{
    // The Saturn region of the 2026-10-07 night (tianwen docs/plans/live-planetary-capture.md).
    private const int RoiX = 1716;
    private const int RoiY = 546;
    private const int RoiWidth = 640;
    private const int RoiHeight = 480;
    private const int Gain = 2252;

    /// <summary>What TianWen's video loop asks <c>GetVideoData</c> to wait (DALCameraDriver.VideoFrameWait).</summary>
    private const int FrameWaitMs = 250;

    /// <summary>A stream that delivers nothing for this long while the binding still answers Timeout
    /// has stalled WITHOUT saying so, which is the failure this probe exists to rule out.</summary>
    private static readonly TimeSpan SilentStallAfter = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ReappearTimeout = TimeSpan.FromSeconds(15);

    /// <summary>A rate run passes with at most one frame dropped in this many: SharpCap's on this camera.</summary>
    private const int DropBar = 1800;

    /// <summary>Time since the probe last reset the camera, for the soak's stall lines.</summary>
    private static readonly Stopwatch SinceReset = new Stopwatch();

    /// <summary>Whether a stall is first nudged (the speed level, then the window) before the stream is
    /// stopped: the recover arm's question.</summary>
    private static bool TryNudges;

    private static int Main(string[] args)
    {
        var arm = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (arm is not ("rate" or "stall" or "pan" or "all" or "soak" or "speedstep" or "recover" or "longexp" or "sizes" or "gcsoak"))
        {
            Console.WriteLine("usage: ToupcamVideoProbe rate|stall|pan|all|soak|speedstep|recover|longexp|sizes|gcsoak [--seconds N] [--cycles N] [--rounds N] [--segment S] [--exposure-ms N]");
            return 1;
        }

        var seconds = IntOption(args, "--seconds", arm is "longexp" ? 30 : 60);
        var exposureMs = IntOption(args, "--exposure-ms", arm is "longexp" ? 3000 : 5);
        var pans = IntOption(args, "--pans", 10);
        var cycles = IntOption(args, "--cycles", 20);
        var rounds = IntOption(args, "--rounds", 4);
        var segment = IntOption(args, "--segment", 60);

        Console.WriteLine($"ToupcamVideoProbe {arm}, {DateTime.Now:yyyy-MM-dd HH:mm}, SDK {ToupcamBrand.ToupTek.Api?.SdkVersion ?? "(not loaded)"}");
        if (Find() is not { } found)
        {
            Console.WriteLine("No ToupTek camera found.");
            return 2;
        }

        Console.WriteLine($"Camera {found.Name} ({found.Brand?.Name}), flags 0x{found.Model.Flag:X16}, model MaxSpeed {found.Model.MaxSpeed}");

        var ok = true;
        if (arm is "rate" or "all")
        {
            ok &= RateArm(TimeSpan.FromSeconds(seconds));
        }

        if (arm is "pan" or "all")
        {
            ok &= arm is "pan" ? PanArm(exposureMs, pans) : PanArm(5, 10);
        }

        if (arm is "stall" or "all")
        {
            ok &= StallArm(cycles);
        }

        if (arm is "speedstep")
        {
            ok &= SpeedStepArm();
        }

        if (arm is "longexp")
        {
            ok &= LongExposureArm(exposureMs, TimeSpan.FromSeconds(seconds));
        }

        if (arm is "sizes")
        {
            ok &= SizesArm();
        }

        if (arm is "gcsoak")
        {
            ok &= GcSoakArm(IntOption(args, "--rounds", 15), TimeSpan.FromSeconds(segment));
        }

        if (arm is "soak" or "recover")
        {
            ok &= SoakArm(rounds, TimeSpan.FromSeconds(segment), recover: arm is "recover");
        }

        Console.WriteLine(ok ? "ALL PASSED" : "SOME CHECKS FAILED");
        return ok ? 0 : 1;
    }

    // ---- Sizes ---------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a CURRENT single frame reports exactly the <c>get_FinalSize</c> width and height (ToupTek.SDK#10's review
    /// points R2.1 and R2.5): at bin 1, 2 and 3, on the whole sensor and on a sub-window whose binned size is 2 more than a
    /// multiple of 4, in 8 and 16 bits, one exposure each through the DAL members as TianWen reads a frame.
    /// <c>PullFrame</c> copies a frame only when its frame info's width and height match the final size, so a read that
    /// succeeds is the match; a misfire reads as a frame that never completes (<c>ExposureInProgress</c>) or fails.
    /// Then the depth switch the frame info cannot see: an exposure cancelled part way, the other depth set, and a longer
    /// exposure started; it must take its own exposure to be ready, or a late frame of the cancelled one was taken for it.
    /// </summary>
    private static bool SizesArm()
    {
        Console.WriteLine();
        Console.WriteLine($"== sizes: each single frame read against get_FinalSize, gain {Gain}, 10 ms; then depth switches after a cancel");
        var camera = OpenFresh();
        var ok = true;
        try
        {
            var (maxW, maxH) = (camera.MaxWidth, camera.MaxHeight);
            Console.WriteLine($"sensor {maxW}x{maxH}, bit depth {camera.BitDepth}");
            Check(camera.SetControlValue(CMOSControlType.Gain, Gain), "set the gain");
            Check(camera.SetControlValue(CMOSControlType.Exposure, 10_000), "set a 10 ms exposure");
            // SetROIFormat refuses RAW16 on a body of 8 bits or fewer, so its 16-bit cases and the depth switches (which need
            // both depths) would only print FAIL or throw: skip them, and say so.
            var has16 = camera.BitDepth > 8;
            if (!has16)
            {
                Console.WriteLine($"bit depth {camera.BitDepth}: RAW16 is refused by the binding, so the 16-bit cases and the depth switches are skipped");
            }

            foreach (var bin in new[] { 1, 2, 3 })
            {
                foreach (var bits16 in has16 ? new[] { false, true } : new[] { false })
                {
                    ok &= SizeCase(camera, bin, bits16, maxW / bin & ~1, maxH / bin & ~1, 0, 0, "whole sensor");
                    // 642x482 at bin 1, 322x242 at bin 2, 214x162 at bin 3: on the 2 px step, off the 4 px grid.
                    ok &= SizeCase(camera, bin, bits16, (640 / bin & ~3) + 2, (480 / bin & ~3) + 2, 102, 54, "sub-window");
                    // Odd binned sizes. At bin 1 the binding sends (width * bin) & ~1, so 641x481 goes out as 640x480 and the SDK
                    // is never given an odd size. At bin 2 (321 on a 642 window) and bin 3 (213 on 638 photosites) the window is
                    // even but the binned frame is odd: the SDK rounds that itself, the manual's "640/3 to get 212".
                    ok &= SizeCase(camera, bin, bits16, 640 / bin | 1, 480 / bin | 1, 102, 54, "odd sub-window");
                }
            }

            if (has16)
            {
                foreach (var (fromBits16, cancelAt) in new[] { (true, 0.5), (true, 0.95), (false, 0.5), (false, 0.95) })
                {
                    ok &= DepthSwitchCase(camera, fromBits16, cancelAt);
                }
            }
        }
        finally
        {
            _ = camera.Close();
        }

        return ok;
    }

    private static bool SizeCase(ToupcamCamera camera, int bin, bool bits16, int width, int height, int x, int y, string what)
    {
        var label = $"bin {bin}, {(bits16 ? 16 : 8),2}-bit, {what} {width}x{height} at ({x}, {y})";
        var set = camera.SetROIFormat(width, height, bin, bits16 ? PixelDataFormat.RAW16 : PixelDataFormat.RAW8);
        var start = set is CMOSErrorCode.Success ? camera.SetStartPosition(x, y) : set;
        var format = camera.GetROIFormat(out var finalW, out var finalH, out _, out _);
        if (set is not CMOSErrorCode.Success || start is not CMOSErrorCode.Success || format is not CMOSErrorCode.Success)
        {
            Console.WriteLine($"{label}: set {set}, start {start}, get_FinalSize {format}  FAIL");
            return false;
        }

        var shot = ExposeAt(camera, finalW, finalH, bits16);
        var rounder = bin == 1 ? "the binding rounded it to even" : "the SDK rounded the binned frame";
        var rounded = finalW != width || finalH != height ? $" ({rounder})" : "";
        Console.WriteLine($"{label}: get_FinalSize {finalW}x{finalH}{rounded}; {shot.What}  {(shot.Ok ? "PASS" : "FAIL")}");
        return shot.Ok;
    }

    private static bool DepthSwitchCase(ToupcamCamera camera, bool fromBits16, double cancelAt)
    {
        const int CancelledUs = 2_000_000;
        const int NextUs = 3_000_000;
        var (width, height) = (642, 482);
        var label = $"{(fromBits16 ? 16 : 8)}-bit 2 s cancelled at {cancelAt * 100:F0} %, then {(fromBits16 ? 8 : 16)}-bit 3 s";
        Check(camera.SetROIFormat(width, height, 1, fromBits16 ? PixelDataFormat.RAW16 : PixelDataFormat.RAW8), "set the first depth");
        Check(camera.SetStartPosition(102, 54), "set the window start");
        Check(camera.SetControlValue(CMOSControlType.Exposure, CancelledUs), "set the cancelled exposure");
        Check(camera.StartLightExposure(), "start the exposure to cancel");
        Thread.Sleep(TimeSpan.FromMicroseconds(CancelledUs * cancelAt));
        var stop = camera.StopExposure();
        Check(camera.SetROIFormat(width, height, 1, fromBits16 ? PixelDataFormat.RAW8 : PixelDataFormat.RAW16), "set the other depth");
        Check(camera.SetControlValue(CMOSControlType.Exposure, NextUs), "set the next exposure");
        var shot = ExposeAt(camera, width, height, !fromBits16);
        // Only "not ready before 95 % of its exposure" is tested. A late frame of the cancelled exposure that landed before
        // the next trigger is removed by the depth-change flush and the drain's CancelExposure flags, so this shows that no
        // frame arrives after the next trigger, not that none was produced. The likely reason it is none:
        // TOUPCAM_OPTION_TRIGGER_CANCEL_MODE defaults to 0, "no frame" (toupcam.h), and the binding never sets it.
        var early = shot.ReadyMs < NextUs / 1000.0 * 0.95;
        var passed = shot.Ok && !early;
        Console.WriteLine($"{label}: stop {stop}; {shot.What}{(early ? "; ready BEFORE its exposure, so a late frame of the cancelled one was read" : "")}  {(passed ? "PASS" : "FAIL")}");
        _ = camera.SetControlValue(CMOSControlType.Exposure, 10_000);
        return passed;
    }

    /// <summary>One single exposure at the exposure set now, read into a buffer of exactly the final size.</summary>
    private static (bool Ok, double ReadyMs, string What) ExposeAt(ToupcamCamera camera, int width, int height, bool bits16)
    {
        var bytes = width * height * (bits16 ? 2 : 1);
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            var clock = Stopwatch.StartNew();
            var started = camera.StartLightExposure();
            var status = ExposureStatus.Working;
            while (started is CMOSErrorCode.Success && status is ExposureStatus.Working && clock.Elapsed < TimeSpan.FromSeconds(15))
            {
                Thread.Sleep(1);
                _ = camera.GetExposureStatus(out status);
            }

            var readyMs = clock.Elapsed.TotalMilliseconds;
            var read = status is ExposureStatus.Success ? camera.GetDataAfterExposure(buffer, bytes) : CMOSErrorCode.GeneralError;
            _ = camera.GetExposureStatus(out var after);
            var ok = started is CMOSErrorCode.Success && read is CMOSErrorCode.Success;
            var mean = ok ? MeanOf(buffer, width * height, bits16) : double.NaN;
            return (ok, readyMs, $"start {started}, {status} after {readyMs:F0} ms, read {read} ({bytes} bytes), then {after}, mean {mean:F1} ADU");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static unsafe double MeanOf(nint buffer, int pixels, bool bits16)
    {
        double sum = 0;
        if (bits16)
        {
            foreach (var p in new ReadOnlySpan<ushort>((void*)buffer, pixels))
            {
                sum += p;
            }
        }
        else
        {
            foreach (var p in new ReadOnlySpan<byte>((void*)buffer, pixels))
            {
                sum += p;
            }
        }

        return sum / pixels;
    }

    // ---- Rate ----------------------------------------------------------------------------------------

    /// <summary>
    /// Three 60 s runs at the Saturn region in 8 bits at 5 ms, each on a fresh open, then one in 16 bits
    /// and one at 2 ms. A run passes at 190 frames a second or more (90 in 16 bits) and no stall; the
    /// 5 ms runs, 8 and 16 bits, also with no more than one frame dropped in <see cref="DropBar"/>.
    /// </summary>
    /// <remarks>
    /// <para>The drop bar is SharpCap's on this camera, the night of 2026-10-07 (about 55 frames dropped
    /// in nearly 100,000, at 15 ms): some frames lost is fine for a planetary stack, more than SharpCap
    /// loses is not.</para>
    /// <para>The 2 ms run's drops are printed and not judged. Its own bar is the rate, about 200: at
    /// 2 ms the readout sets the rate, and there this camera loses frames on its own, at every speed
    /// level (1 in 925 to 1 in 22,809 in the runs of 2026-10-15), so holding it to the 5 ms bar would
    /// fail a working stream.</para>
    /// </remarks>
    private static bool RateArm(TimeSpan duration)
    {
        Console.WriteLine();
        Console.WriteLine($"== rate: {RoiWidth}x{RoiHeight} at ({RoiX}, {RoiY}), gain {Gain}, {duration.TotalSeconds:F0} s per run after 1 s settling, each run on a fresh open");
        var ok = true;
        (string Label, bool Bits16, int ExposureUs, double MinFps, bool DropsJudged)[] runs =
        [
            ("8-bit, 5 ms", false, 5000, 190, true),
            ("8-bit, 5 ms", false, 5000, 190, true),
            ("8-bit, 5 ms", false, 5000, 190, true),
            ("16-bit, 5 ms", true, 5000, 90, true),
            ("8-bit, 2 ms", false, 2000, 190, false),
        ];

        for (var i = 0; i < runs.Length; i++)
        {
            var run = runs[i];
            var camera = OpenFresh();
            try
            {
                Configure(camera, run.Bits16, run.ExposureUs, RoiX, RoiY);
                var result = Stream(camera, run.Bits16, TimeSpan.FromSeconds(1), duration);
                var dropsHeld = !run.DropsJudged || (result.Dropped is { } lost && lost * DropBar <= result.Frames);
                var passed = result.Stall is null && result.Fps >= run.MinFps && dropsHeld;
                ok &= passed;
                var oneIn = (result.Dropped is > 0 ? $" (1 in {result.Frames / result.Dropped.Value})" : "") + (run.DropsJudged ? "" : ", not judged");
                Console.WriteLine($"run {i + 1}: {run.Label}: {result.Frames} frames in {result.Seconds:F2} s = {result.Fps:F1} fps by Stopwatch; "
                    + $"get_FrameRate {Format(result.SdkFps)}; dropped {Format(result.Dropped)}{oneIn}; stalls {(result.Stall is null ? 0 : 1)}{Describe(result)}; "
                    + $"timeouts {result.Timeouts}; mean {result.MeanAdu:F1} ADU; stop {result.StopCode} in {result.StopMs:F0} ms  {(passed ? "PASS" : "FAIL")}");
            }
            finally
            {
                _ = camera.Close();
            }
        }

        return ok;
    }

    // ---- Stall ---------------------------------------------------------------------------------------

    /// <summary>
    /// Stop, reconfigure and start on ONE handle, <paramref name="cycles"/> times, alternating the depth
    /// and moving the window, 3 s of stream each. A stall must come back from <c>GetVideoData</c> as an
    /// error within about 2 s of the last frame, and <c>ResetDevice</c> then a fresh open must stream
    /// again. One deliberate reset follows whether or not anything stalled, so the recovery path is
    /// always exercised, and then the single exposures straight after a stream.
    /// </summary>
    /// <remarks>
    /// A stall that begins in the last second of a cycle is caught by the stop instead, before the
    /// SDK's no-packet timeout fires: the switch back to trigger mode then blocks about 5 s. Such a
    /// stop is counted apart, as "caught by the stop".
    /// </remarks>
    private static bool StallArm(int cycles)
    {
        Console.WriteLine();
        Console.WriteLine($"== stall: {cycles} stop / reconfigure / start cycles on one handle, 3 s each, 5 ms, depth alternating, window stepping 64 px");
        var ok = true;
        int stalls = 0, surfaced = 0, silent = 0, recovered = 0, caughtByStop = 0;
        var worstLatency = 0d;
        var camera = OpenFresh();
        try
        {
            for (var cycle = 1; cycle <= cycles; cycle++)
            {
                var bits16 = cycle % 2 == 0;
                var x = RoiX + cycle % 4 * 64;
                Configure(camera, bits16, 5000, x, RoiY);
                var result = Stream(camera, bits16, TimeSpan.Zero, TimeSpan.FromSeconds(3));
                var line = $"cycle {cycle,2}: {(bits16 ? 16 : 8),2}-bit at ({x}, {RoiY}): {result.Frames} frames, {result.Fps:F1} fps, dropped {Format(result.Dropped)}, stop {result.StopCode} in {result.StopMs:F0} ms";
                if (result.Stall is null)
                {
                    if (result.StopMs > 2000)
                    {
                        caughtByStop++;
                        line += "; the stop blocked, so the stream had stalled at its end";
                    }

                    Console.WriteLine(line);
                    continue;
                }

                stalls++;
                if (result.Stall is "silent")
                {
                    silent++;
                }
                else
                {
                    surfaced++;
                    worstLatency = Math.Max(worstLatency, result.StallLatency);
                }

                Console.WriteLine($"{line}; STALL{Describe(result)}");
                camera = ResetAndReopen(camera, out var streamedAgain);
                if (streamedAgain)
                {
                    recovered++;
                }
            }

            var stallsOk = silent == 0 && recovered == stalls && worstLatency <= 2.5;
            ok &= stallsOk;
            Console.WriteLine($"stall summary: {cycles} cycles, {stalls} stalls, {surfaced} surfaced as an error (worst {worstLatency:F2} s after the last frame), "
                + $"{silent} silent, {caughtByStop} caught by the stop, {recovered} of {stalls} streaming again after ResetDevice and a fresh open  {(stallsOk ? "PASS" : "FAIL")}");

            Console.WriteLine("deliberate reset:");
            camera = ResetAndReopen(camera, out var streamsAfterReset);
            ok &= streamsAfterReset;

            ok &= SingleExposureAfterStream(camera);
        }
        finally
        {
            _ = camera.Close();
        }

        return ok;
    }

    /// <summary>Resets the camera, waits for it to come back, opens it afresh and streams 3 s.</summary>
    private static ToupcamCamera ResetAndReopen(ToupcamCamera camera, out bool streamedAgain)
    {
        var clock = Stopwatch.StartNew();
        var reset = camera.ResetDevice();
        ToupcamCamera? back = null;
        while (clock.Elapsed < ReappearTimeout)
        {
            Thread.Sleep(200);
            if (Find() is { } found && found.Open())
            {
                back = found;
                break;
            }
        }

        if (back is not { } reopened)
        {
            Console.WriteLine($"  ResetDevice {reset}; the camera did NOT come back within {ReappearTimeout.TotalSeconds:F0} s");
            throw new InvalidOperationException("camera lost after a reset");
        }

        var reappeared = clock.Elapsed.TotalSeconds;
        Configure(reopened, false, 5000, RoiX, RoiY);
        var result = Stream(reopened, false, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        streamedAgain = result.Stall is null && result.Frames > 0 && result.Dropped is not null;
        Console.WriteLine($"  ResetDevice {reset}; open again after {reappeared:F1} s; fresh stream {result.Frames} frames, {result.Fps:F1} fps, "
            + $"dropped {Format(result.Dropped)}{(result.Stall is null ? "" : "; STALLED AGAIN" + Describe(result))}");
        return reopened;
    }

    /// <summary>
    /// A stream, its stop, and at once two 200 ms single exposures at the highest gain. Each must take
    /// at least its exposure to arrive, and the two must agree: a video frame left over from the
    /// stream and read as the first exposure looks like the stream's (5 ms, gain 2252), not like the
    /// second exposure.
    /// </summary>
    private static bool SingleExposureAfterStream(ToupcamCamera camera)
    {
        Configure(camera, false, 5000, RoiX, RoiY);
        var stream = Stream(camera, false, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Check(camera.SetControlValue(CMOSControlType.Exposure, 200_000), "set a 200 ms exposure");
        // The highest gain, so a capped camera still tells the frames apart: its read noise lifts the
        // brightest pixels far above the stream's, where 200 ms of dark current alone does not.
        if (camera.TryGetControlRange(CMOSControlType.Gain, out _, out var highestGain))
        {
            Check(camera.SetControlValue(CMOSControlType.Gain, highestGain), "set the highest gain");
        }

        var first = Expose(camera);
        var second = Expose(camera);
        var agree = Math.Abs(first.Bright - second.Bright) <= 0.15 * second.Bright + 1;
        // At the highest gain the brightest 0.1 percent (read noise and hot pixels) reads far above the
        // stream's at 2252, so a leftover stream frame cannot pass for a single exposure. Where it does
        // not, the comparison cannot tell them apart, and says so rather than passing.
        var telling = second.Bright > 2 * stream.Bright + 2;
        var passed = first.Ok && second.Ok && agree && telling;
        Console.WriteLine($"single exposures after a stream ({stream.Frames} frames, brightest 0.1 % at {stream.Bright:F1} ADU, "
            + $"{(stream.Stall is null ? "" : "the stream STALLED" + Describe(stream) + ", ")}stop {stream.StopCode} in {stream.StopMs:F0} ms): "
            + $"first {first.What}, second {second.What}; {(agree ? "they agree" : "they DIFFER, so the first was not its own exposure")}"
            + $"{(telling ? "" : "; INCONCLUSIVE, the exposures read like the stream here")}  {(passed ? "PASS" : "FAIL")}");
        return passed;
    }

    /// <summary>One single exposure at the exposure set now: started, awaited, read, and its mean.</summary>
    private static (bool Ok, double Bright, string What) Expose(ToupcamCamera camera)
    {
        var clock = Stopwatch.StartNew();
        var started = camera.StartLightExposure();
        var status = ExposureStatus.Working;
        while (started is CMOSErrorCode.Success && status is ExposureStatus.Working && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(1);
            _ = camera.GetExposureStatus(out status);
        }

        var took = clock.Elapsed.TotalSeconds;
        var buffer = Marshal.AllocHGlobal(RoiWidth * RoiHeight);
        try
        {
            var read = status is ExposureStatus.Success ? camera.GetDataAfterExposure(buffer, RoiWidth * RoiHeight) : CMOSErrorCode.GeneralError;
            var mean = read is CMOSErrorCode.Success ? MeanAdu(buffer, false) : double.NaN;
            var bright = read is CMOSErrorCode.Success ? BrightestAdu(buffer) : double.NaN;
            var ok = started is CMOSErrorCode.Success && read is CMOSErrorCode.Success && took >= 0.2;
            return (ok, bright, $"{(ok ? "" : $"start {started} status {status} read {read} ")}{took * 1000:F0} ms, mean {mean:F1}, brightest 0.1 % {bright:F1} ADU");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---- Pan -----------------------------------------------------------------------------------------

    /// <summary>
    /// Moves the window by 64 px while the stream runs, <paramref name="pans"/> times back and forth, at
    /// <paramref name="exposureMs"/>. A pan holds when the picture moved by exactly that much, the camera
    /// lost at most one frame to it (its own frame count, through <c>TryGetDroppedFrames</c>; a restart
    /// would lose the 40 or so of its 200 ms), and the stream did not stall.
    /// </summary>
    /// <remarks>
    /// <para>How long <c>SetStartPosition</c> blocks its caller, and the longest wait between two
    /// frames as the reader saw them, are printed but not judged: the stream runs on while the call
    /// blocks, its frames queuing in the ring, so the reader's gap measures the call rather than the
    /// camera.</para>
    /// <para>At an exposure of a second or more the pictures compared are single frames, not averages of
    /// 16, and each pan is read for twice the exposure plus 1.5 s: the frame a pan costs is a whole
    /// exposure without a packet, so a stall timeout armed at the exposure plus 1 s would fire in that
    /// time if it is going to.</para>
    /// </remarks>
    private static bool PanArm(int exposureMs, int pans)
    {
        Console.WriteLine();
        var camera = OpenFresh();
        var isLong = exposureMs >= 1000;
        var averaged = isLong ? 1 : 16;
        var window = isLong ? TimeSpan.FromMilliseconds(2 * exposureMs + 1500) : TimeSpan.FromMilliseconds(500);
        Console.WriteLine($"== pan: SetStartPosition by 64 px mid-stream, 8-bit, {exposureMs} ms, {pans} pans, pictures of {averaged} frame(s) compared; "
            + $"CanPanRoiWhileStreaming = {camera.CanPanRoiWhileStreaming}");
        var frameBytes = RoiWidth * RoiHeight;
        var buffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            Configure(camera, false, exposureMs * 1000, RoiX, RoiY);
            Check(camera.StartVideoCapture(), "start the stream");
            var clock = Stopwatch.StartNew();
            _ = ReadFor(camera, buffer, frameBytes, clock, TimeSpan.FromSeconds(1), null);
            var x = RoiX;
            var ok = true;
            for (var pan = 1; pan <= pans; pan++)
            {
                float[] before;
                try
                {
                    before = Average(camera, buffer, frameBytes, averaged);
                }
                catch (InvalidOperationException ex)
                {
                    Console.WriteLine($"pan {pan}: STREAM ENDED at {clock.Elapsed.TotalSeconds:F2} s, before the pan: {ex.Message}");
                    ok = false;
                    break;
                }

                _ = camera.TryGetDroppedFrames(out var droppedBefore);
                var dx = pan % 2 == 1 ? 64 : -64;
                var calledAt = clock.Elapsed;
                var code = camera.SetStartPosition(x + dx, RoiY);
                var callMs = (clock.Elapsed - calledAt).TotalMilliseconds;
                if (code is not CMOSErrorCode.Success)
                {
                    Console.WriteLine($"pan {pan}: SetStartPosition({x + dx}, {RoiY}) answered {code}; panning mid-stream is refused");
                    ok = camera.CanPanRoiWhileStreaming is false && code is CMOSErrorCode.VideoModeActive;
                    break;
                }

                x += dx;
                var arrivals = new List<double>();
                var after = ReadFor(camera, buffer, frameBytes, clock, window, arrivals);
                var endedAt = after is null ? (TimeSpan?)null : clock.Elapsed;
                float[]? later = null;
                if (after is null)
                {
                    try
                    {
                        later = Average(camera, buffer, frameBytes, averaged);
                    }
                    catch (InvalidOperationException)
                    {
                        after = CMOSErrorCode.GeneralError;
                        endedAt = clock.Elapsed;
                    }
                }

                var (shift, contrast) = later is null ? (int.MinValue, double.NaN) : BestShift(before, later);
                var gaps = arrivals.Zip(arrivals.Skip(1), (a, b) => b - a).ToList();
                var firstGap = arrivals.Count > 0 ? arrivals[0] - calledAt.TotalMilliseconds : double.NaN;
                var maxGap = gaps.Count > 0 ? Math.Max(gaps.Max(), firstGap) : double.NaN;
                var median = gaps.Count > 0 ? gaps.Order().ElementAt(gaps.Count / 2) : double.NaN;
                var counted = camera.TryGetDroppedFrames(out var droppedAfter);
                var lost = droppedAfter - droppedBefore;
                var moved = shift == dx;
                ok &= after is null && moved && counted && lost <= 1;
                var lastArrival = arrivals.Count > 0 ? arrivals[^1] : double.NaN;
                Console.WriteLine($"pan {pan}: to ({x}, {RoiY}) by {dx,3} at {calledAt.TotalSeconds:F2} s: "
                    + $"{(later is null ? "picture not compared" : $"picture moved {shift,4} px (match contrast {contrast:F2})")}; camera lost {(counted ? lost.ToString(CultureInfo.InvariantCulture) : "n/a")} frame(s); "
                    + $"call {callMs:F1} ms; reader: {arrivals.Count} frames in the next {window.TotalMilliseconds:F0} ms, first after {firstGap:F1} ms, longest gap {maxGap:F1} ms (median {median:F1})"
                    + $"{(after is null ? "" : $"; STREAM ENDED {after} at {endedAt!.Value.TotalSeconds:F2} s, {(endedAt.Value - calledAt).TotalSeconds:F2} s after the pan"
                        + (double.IsNaN(lastArrival) ? "" : $", {endedAt.Value.TotalMilliseconds / 1000 - lastArrival / 1000:F2} s after the last frame"))}");
                if (after is not null)
                {
                    break;
                }
            }

            var stopped = camera.StopVideoCapture();
            Console.WriteLine($"pan summary: {(ok ? "the window moves mid-stream with no restart and no stall" : "panning mid-stream does NOT hold")}; stop {stopped}  {(ok ? "PASS" : "FAIL")}");
            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = camera.Close();
        }
    }

    /// <summary>Reads frames for <paramref name="span"/>, noting each arrival; the error that ended the
    /// stream, or null.</summary>
    private static CMOSErrorCode? ReadFor(ToupcamCamera camera, nint buffer, int frameBytes, Stopwatch clock, TimeSpan span, List<double>? arrivals)
    {
        var until = clock.Elapsed + span;
        while (clock.Elapsed < until)
        {
            var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
            if (code is CMOSErrorCode.Success)
            {
                arrivals?.Add(clock.Elapsed.TotalMilliseconds);
            }
            else if (code is not CMOSErrorCode.Timeout)
            {
                return code;
            }
        }

        return null;
    }

    /// <summary>The mean of the next <paramref name="count"/> 8-bit frames, per pixel.</summary>
    private static unsafe float[] Average(ToupcamCamera camera, nint buffer, int frameBytes, int count)
    {
        var sum = new float[frameBytes];
        var taken = 0;
        while (taken < count)
        {
            var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
            if (code is CMOSErrorCode.Timeout)
            {
                continue;
            }

            Check(code, "read a frame to average");
            var pixels = new ReadOnlySpan<byte>((void*)buffer, frameBytes);
            for (var i = 0; i < frameBytes; i++)
            {
                sum[i] += pixels[i];
            }

            taken++;
        }

        for (var i = 0; i < frameBytes; i++)
        {
            sum[i] /= count;
        }

        return sum;
    }

    /// <summary>
    /// The horizontal shift s (even, within 128 px) that best maps <paramref name="later"/> onto
    /// <paramref name="before"/> as later(x) = before(x + s), and how distinct that match is: the
    /// median difference over all shifts divided by the best, so 1 means the picture has no structure
    /// to match and the shift means nothing.
    /// </summary>
    private static (int Shift, double Contrast) BestShift(float[] before, float[] later)
    {
        var scores = new List<(int Shift, double Score)>();
        for (var shift = -128; shift <= 128; shift += 2)
        {
            double total = 0;
            long n = 0;
            for (var y = 0; y < RoiHeight; y += 4)
            {
                var row = y * RoiWidth;
                for (var x = Math.Max(0, -shift); x < Math.Min(RoiWidth, RoiWidth - shift); x += 2)
                {
                    total += Math.Abs(later[row + x] - before[row + x + shift]);
                    n++;
                }
            }

            scores.Add((shift, total / n));
        }

        var best = scores.MinBy(s => s.Score);
        var median = scores.Select(s => s.Score).Order().ElementAt(scores.Count / 2);
        return (best.Shift, best.Score > 0 ? median / best.Score : double.PositiveInfinity);
    }

    // ---- Speed step ----------------------------------------------------------------------------------

    /// <summary>
    /// Changes the speed level of a running 5 ms stream eight times and measures what each change
    /// costs: how long the call blocks, how long the frames stop, how many the camera loses, the rate a
    /// second later, and any stall. An adaptive bandwidth wants this cheap, and without a restart.
    /// </summary>
    private static bool SpeedStepArm()
    {
        Console.WriteLine();
        Console.WriteLine("== speedstep: BandwidthOverload (the speed level) changed on a running stream, 8-bit, 5 ms, 2 s per level");
        var camera = OpenFresh();
        var frameBytes = RoiWidth * RoiHeight;
        var buffer = Marshal.AllocHGlobal(frameBytes);
        var ok = true;
        try
        {
            Configure(camera, false, 5000, RoiX, RoiY);
            Check(camera.StartVideoCapture(), "start the stream");
            var clock = Stopwatch.StartNew();
            var settled = ReadFor(camera, buffer, frameBytes, clock, TimeSpan.FromSeconds(2), null);
            if (settled is not null)
            {
                Console.WriteLine($"the stream ended before the first step: {settled}");
                return false;
            }

            foreach (var level in new[] { 1, 2, 0, 2, 1, 0, 1, 2 })
            {
                _ = camera.TryGetDroppedFrames(out var droppedBefore);
                var arrivals = new List<double>();
                var calledAt = clock.Elapsed.TotalMilliseconds;
                var code = camera.SetControlValue(CMOSControlType.BandwidthOverload, level);
                var callMs = clock.Elapsed.TotalMilliseconds - calledAt;
                var ended = ReadFor(camera, buffer, frameBytes, clock, TimeSpan.FromSeconds(2), arrivals);
                var counted = camera.TryGetDroppedFrames(out var droppedAfter);
                var firstAfter = arrivals.Count > 0 ? arrivals[0] - calledAt : double.NaN;
                var gaps = arrivals.Zip(arrivals.Skip(1), (a, b) => b - a).ToList();
                var longest = gaps.Count > 0 ? Math.Max(gaps.Max(), firstAfter) : double.NaN;
                var settledFps = arrivals.Count(t => t - calledAt >= 1000);
                var held = code is CMOSErrorCode.Success && ended is null;
                ok &= held;
                Console.WriteLine($"to level {level}: {code} in {callMs:F1} ms; first frame after {firstAfter:F1} ms, longest gap {longest:F1} ms; "
                    + $"{settledFps} fps in the second after; camera lost {(counted ? (droppedAfter - droppedBefore).ToString(CultureInfo.InvariantCulture) : "n/a")}"
                    + $"{(ended is null ? "" : "; STREAM ENDED " + ended)}");
                if (ended is not null)
                {
                    break;
                }
            }

            _ = camera.StopVideoCapture();
            Console.WriteLine($"speedstep summary: {(ok ? "the speed level changes on a running stream" : "a change did NOT hold")}  {(ok ? "PASS" : "FAIL")}");
            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = camera.Close();
        }
    }

    // ---- Long exposure -------------------------------------------------------------------------------

    /// <summary>
    /// Whether a stream whose exposure outlasts the SDK's no-packet (1 s) and no-frame (2 s) timeouts
    /// survives them: (a) a stream at <paramref name="exposureMs"/> for <paramref name="span"/>; (b) a 5 ms
    /// stream switched to <paramref name="exposureMs"/> after 3 s and read for <paramref name="span"/>
    /// more; (c) a stream at <paramref name="exposureMs"/> switched to 5 ms after two long frames, read for
    /// <paramref name="span"/> more, which must not take the long frame still in flight for a stall.
    /// Every long frame is printed with its time, and every answer but Success and Timeout with its time
    /// and the time since the last frame; a fault restarts the stream, so the count says how often.
    /// </summary>
    private static bool LongExposureArm(int exposureMs, TimeSpan span)
    {
        Console.WriteLine();
        Console.WriteLine($"== longexp: 8-bit {RoiWidth}x{RoiHeight} at ({RoiX}, {RoiY}), gain {Gain}, {exposureMs} ms exposures against the SDK's stall timeouts, read with a {FrameWaitMs} ms wait");
        var camera = OpenFresh();
        try
        {
            var longUs = exposureMs * 1000;
            var a = LongExposureRun(camera, $"(a) a stream at {exposureMs} ms", longUs, null, TimeSpan.Zero, span);
            var b = LongExposureRun(camera, $"(b) a 5 ms stream changed to {exposureMs} ms after 3 s", 5000, longUs, TimeSpan.FromSeconds(3), span);
            var after = TimeSpan.FromMilliseconds(2 * exposureMs + exposureMs / 3);
            var c = LongExposureRun(camera, $"(c) a stream at {exposureMs} ms changed to 5 ms after {after.TotalSeconds:F1} s", longUs, 5000, after, span);
            return a && b && c;
        }
        finally
        {
            _ = camera.Close();
        }
    }

    private static bool LongExposureRun(ToupcamCamera camera, string label, int startUs, int? switchToUs, TimeSpan switchAfter, TimeSpan span)
    {
        const int LongUs = 1_000_000;
        var frameBytes = RoiWidth * RoiHeight;
        var buffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            Console.WriteLine(label + ":");
            Configure(camera, false, startUs, RoiX, RoiY);
            Check(camera.StartVideoCapture(), "start the stream");
            var clock = Stopwatch.StartNew();
            var end = switchAfter + span;
            var exposureUs = startUs;
            TimeSpan? switchedAt = null;
            long longFrames = 0, shortFrames = 0, framesSinceSwitch = 0;
            var faults = 0;
            var lastFrame = TimeSpan.Zero;
            while (clock.Elapsed < end)
            {
                if (switchToUs is { } to && switchedAt is null && clock.Elapsed >= switchAfter)
                {
                    var set = camera.SetControlValue(CMOSControlType.Exposure, to);
                    switchedAt = clock.Elapsed;
                    Console.WriteLine($"  {switchedAt.Value.TotalSeconds,6:F2} s: exposure set to {to / 1000.0:0.###} ms mid-stream: {set}, after {longFrames + shortFrames} frames");
                    exposureUs = to;
                }

                var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
                var now = clock.Elapsed;
                if (code is CMOSErrorCode.Success)
                {
                    var interval = now - lastFrame;
                    var isLong = interval.TotalMilliseconds > 500;
                    if (isLong)
                    {
                        longFrames++;
                    }
                    else
                    {
                        shortFrames++;
                    }

                    if (switchedAt is not null)
                    {
                        framesSinceSwitch++;
                    }

                    // Every long frame, and the first few after a switch, which show what was in flight.
                    if (isLong || (switchedAt is not null && framesSinceSwitch <= 3))
                    {
                        Console.WriteLine($"  {now.TotalSeconds,6:F2} s: {(isLong ? "long" : "short")} frame, {interval.TotalSeconds:F2} s after the last, mean {MeanAdu(buffer, false):F1} ADU");
                    }

                    lastFrame = now;
                    continue;
                }

                if (code is CMOSErrorCode.Timeout)
                {
                    continue;
                }

                faults++;
                var restart = Stopwatch.StartNew();
                _ = camera.StopVideoCapture();
                var started = camera.StartVideoCapture();
                Console.WriteLine($"  {now.TotalSeconds,6:F2} s: FAULT {code}, {(now - lastFrame).TotalSeconds:F2} s after the last frame; stream restarted ({started}) in {restart.Elapsed.TotalMilliseconds:F0} ms");
                lastFrame = clock.Elapsed;
            }

            var stopClock = Stopwatch.StartNew();
            var stopped = camera.StopVideoCapture();
            var longPhase = startUs >= LongUs
                ? (switchedAt ?? end) - TimeSpan.Zero
                : end - (switchedAt ?? end);
            var due = (int)(longPhase.TotalMilliseconds * 1000 / Math.Max(startUs, switchToUs ?? 0));
            var shortPhase = startUs < LongUs ? (switchedAt ?? end) : end - (switchedAt ?? end);
            var passed = faults == 0 && longFrames >= due - 1 && (shortPhase < TimeSpan.FromSeconds(1) || shortFrames > 0);
            Console.WriteLine($"  {label}: {longFrames} long frames in {longPhase.TotalSeconds:F1} s (about {due} due), {shortFrames} short frames in {shortPhase.TotalSeconds:F1} s, "
                + $"{faults} faults; stop {stopped} in {stopClock.Elapsed.TotalMilliseconds:F0} ms  {(passed ? "PASS" : "FAIL")}");
            return passed;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---- GC soak -------------------------------------------------------------------------------------

    /// <summary>Whether the pressure thread is working: set by a GC-pressure cell's segment for its length.</summary>
    private static bool PressureOn;

    /// <summary>
    /// Whether garbage-collection pauses set off the stalls at 5 ms (the planetary case). Two cells, both 5 ms at the top
    /// speed level, 8 bits at the Saturn window, taken in turn in <paramref name="segment"/>-long segments for
    /// <paramref name="rounds"/> rounds from a reset, so the camera's good and bad spells fall on both: one with the heap
    /// quiet (only the probe's own reads), one with a thread that keeps about 300 MB of small objects alive, replaces a
    /// slice of them and forces a blocking, compacting gen-2 collection at least 500 ms apart (the timer restarts after each collect), which stops every managed thread,
    /// the SDK's callbacks into the binding included. A stall is recovered as the soak does; each says how long the GC
    /// paused in the 3 s before it was seen. If the pressure cell stalls far more often, GC pauses can cause a stall.
    /// </summary>
    private static bool GcSoakArm(int rounds, TimeSpan segment)
    {
        Console.WriteLine();
        Console.WriteLine($"== gcsoak: 8-bit {RoiWidth}x{RoiHeight} at ({RoiX}, {RoiY}), gain {Gain}, 5 ms at the top speed level, "
            + $"quiet heap against forced blocking gen-2 collections at least 500 ms apart, {segment.TotalSeconds:F0} s segments alternating, {rounds} rounds, from a reset; "
            + $"{(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")} GC, latency mode {System.Runtime.GCSettings.LatencyMode}");
        var stop = false;
        var pressure = new Thread(() =>
        {
            // About 300 MB in 600,000 objects of 500 bytes, held by reference arrays so marking has work to do.
            const int Slots = 600_000;
            var live = new byte[Slots][];
            var random = new Random(1);
            for (var i = 0; i < Slots; i++)
            {
                live[i] = new byte[500];
            }

            var forced = Stopwatch.StartNew();
            while (!Volatile.Read(ref stop))
            {
                if (!Volatile.Read(ref PressureOn))
                {
                    Thread.Sleep(20);
                    continue;
                }

                for (var i = 0; i < 20_000; i++)
                {
                    live[random.Next(Slots)] = new byte[500];
                }

                if (forced.ElapsedMilliseconds >= 500)
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    forced.Restart();
                }
            }

            GC.KeepAlive(live);
        })
        { IsBackground = true, Name = "GC pressure" };
        pressure.Start();

        var camera = ResetOnly(OpenFresh());
        Console.WriteLine($"reset at the start, open again after {SinceReset.Elapsed.TotalSeconds:F1} s");
        var top = camera.TryGetControlRange(CMOSControlType.BandwidthOverload, out _, out var highest) ? highest : 0;
        var cells = new List<SoakCell> { new(5000, top), new(5000, top, pressure: true) };
        var completed = true;
        try
        {
            for (var round = 0; round < rounds; round++)
            {
                for (var i = 0; i < cells.Count; i++)
                {
                    camera = SoakSegment(camera, cells[(i + round) % cells.Count], segment, round + 1);
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            completed = false;
            Console.WriteLine($"GC SOAK ABORTED: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref PressureOn, false);
            Volatile.Write(ref stop, true);
            _ = camera.Close();
        }

        Console.WriteLine();
        Console.WriteLine("| Cell | Streamed | fps | Delivered fps | Dropped | Stalls | Per hour | Seconds per stall | Frames per stall | Gen 0/1/2 | GC paused | Paused per second | Restart | Reopen | Reset |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var cell in cells)
        {
            var wall = cell.Seconds + cell.RecoverySeconds;
            Console.WriteLine($"| {cell.Label} | {cell.Seconds:F0} s | {(cell.Seconds > 0 ? cell.Frames / cell.Seconds : 0):F1} | {(wall > 0 ? cell.Frames / wall : 0):F1} "
                + $"| {cell.Dropped}{(cell.UnknownDrops > 0 ? $" (+{cell.UnknownDrops} unknown)" : "")} | {cell.Stalls} | {(cell.Seconds > 0 ? cell.Stalls * 3600 / cell.Seconds : 0):F0} "
                + $"| {(cell.Stalls > 0 ? (cell.Seconds / cell.Stalls).ToString("F0", CultureInfo.InvariantCulture) : "none")} "
                + $"| {(cell.Stalls > 0 ? (cell.Frames / cell.Stalls).ToString(CultureInfo.InvariantCulture) : "none")} "
                + $"| {cell.Gen0}/{cell.Gen1}/{cell.Gen2} | {cell.GcPauseMs / 1000:F1} s | {(cell.Seconds > 0 ? cell.GcPauseMs / cell.Seconds : 0):F0} ms "
                + $"| {cell.Restarted} | {cell.Reopened} | {cell.Reset} |");
        }

        return completed;
    }

    // ---- Soak ----------------------------------------------------------------------------------------

    /// <summary>One cell of the soak matrix and everything measured in it.</summary>
    private sealed class SoakCell(int exposureUs, int speed, bool pressure = false)
    {
        public int ExposureUs { get; } = exposureUs;
        public int Speed { get; } = speed;
        public bool Pressure { get; } = pressure;
        public string Label => $"{ExposureUs / 1000.0,4:0.#} ms, speed {Speed}{(Pressure ? ", GC pressure" : "")}";
        public int Gen0;
        public int Gen1;
        public int Gen2;
        public double GcPauseMs;
        public double Seconds;
        public long Frames;
        public long Dropped;
        public int UnknownDrops;
        public int Stalls;
        public int Warned;
        public int SpeedNudged;
        public int WindowNudged;
        public int Restarted;
        public int Reopened;
        public int Reset;
        public double RecoverySeconds;
    }

    /// <summary>
    /// Every exposure (5, 15 and 2 ms) at every speed level, 8 bits at the Saturn window, in
    /// <paramref name="segment"/>-long segments taken round-robin for <paramref name="rounds"/> rounds,
    /// each round starting one cell later, so that every cell samples the camera's good and bad spells
    /// alike. It starts from a reset. A stall is recovered by the cheapest step that works (the stream
    /// stopped and started on the same handle, then a close and open, then <c>ResetDevice</c>), each
    /// timed from the last frame to the first again; per stall, the frames dropped in the 10 s before it
    /// say whether drops warn of one.
    /// </summary>
    /// <remarks>
    /// With <paramref name="recover"/> it is the recover arm instead: 5 ms only, at the top speed level
    /// and the one below it, and a stall is first nudged, the speed level set to its neighbour and back
    /// and then the window moved 2 px and back, each given 2 s to bring frames back, before the stream is
    /// stopped. The question is whether a stall can be undone without the stop, which blocks about 5 s
    /// on a stalled camera.
    /// </remarks>
    private static bool SoakArm(int rounds, TimeSpan segment, bool recover)
    {
        TryNudges = recover;
        Console.WriteLine();
        Console.WriteLine(recover
            ? $"== recover: 8-bit {RoiWidth}x{RoiHeight} at ({RoiX}, {RoiY}), gain {Gain}, 5 ms at the top two speed levels, "
                + $"{segment.TotalSeconds:F0} s segments alternating, {rounds} rounds, from a reset; a stall is nudged before it is stopped"
            : $"== soak: 8-bit {RoiWidth}x{RoiHeight} at ({RoiX}, {RoiY}), gain {Gain}; every exposure at every speed level, "
                + $"{segment.TotalSeconds:F0} s segments round-robin, {rounds} rounds, from a reset");
        var camera = ResetOnly(OpenFresh());
        Console.WriteLine($"reset at the start, open again after {SinceReset.Elapsed.TotalSeconds:F1} s");
        var speeds = camera.TryGetControlRange(CMOSControlType.BandwidthOverload, out var lowest, out var highest)
            ? Enumerable.Range(lowest, highest - lowest + 1).Reverse().ToArray()
            : [0];
        var cells = recover
            ? speeds.Take(2).Select(speed => new SoakCell(5000, speed)).ToList()
            : new[] { 5000, 15000, 2000 }.SelectMany(exposure => speeds.Select(speed => new SoakCell(exposure, speed))).ToList();
        var completed = true;
        try
        {
            for (var round = 0; round < rounds; round++)
            {
                for (var i = 0; i < cells.Count; i++)
                {
                    camera = SoakSegment(camera, cells[(i + round) % cells.Count], segment, round + 1);
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            completed = false;
            Console.WriteLine($"SOAK ABORTED: {ex.Message}");
        }
        finally
        {
            _ = camera.Close();
        }

        Console.WriteLine();
        Console.WriteLine("| Exposure, speed | Streamed | fps | Delivered fps | Dropped | 1 in | Stalls | Per hour | Drops in the 10 s before | Speed nudge | Window nudge | Restart | Reopen | Reset | Mean recovery |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var cell in cells)
        {
            var oneIn = cell.Dropped > 0 ? (cell.Frames / cell.Dropped).ToString(CultureInfo.InvariantCulture) : "none";
            var wall = cell.Seconds + cell.RecoverySeconds;
            Console.WriteLine($"| {cell.Label} | {cell.Seconds:F0} s | {(cell.Seconds > 0 ? cell.Frames / cell.Seconds : 0):F1} | {(wall > 0 ? cell.Frames / wall : 0):F1} "
                + $"| {cell.Dropped}{(cell.UnknownDrops > 0 ? $" (+{cell.UnknownDrops} unknown)" : "")} "
                + $"| {oneIn} | {cell.Stalls} | {(cell.Seconds > 0 ? cell.Stalls * 3600 / cell.Seconds : 0):F0} | {cell.Warned} of {cell.Stalls} "
                + $"| {cell.SpeedNudged} | {cell.WindowNudged} | {cell.Restarted} | {cell.Reopened} | {cell.Reset} | {(cell.Stalls > 0 ? cell.RecoverySeconds / cell.Stalls : 0):F1} s |");
        }

        return completed;
    }

    /// <summary>One segment of one cell: configure, stream, recover from any stall, stop.</summary>
    private static ToupcamCamera SoakSegment(ToupcamCamera camera, SoakCell cell, TimeSpan span, int round)
    {
        var frameBytes = RoiWidth * RoiHeight;
        var buffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            Configure(camera, false, cell.ExposureUs, RoiX, RoiY, cell.Speed);
            var (gen0, gen1, gen2, paused) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());
            Volatile.Write(ref PressureOn, cell.Pressure);
            Check(camera.StartVideoCapture(), "start the stream");
            var clock = Stopwatch.StartNew();
            // The process's total GC pause every 100 ms of frames, so a stall can say how long the GC held threads before it.
            var pauses = new Queue<(TimeSpan At, TimeSpan Paused)>();
            var nextPause = TimeSpan.Zero;
            var lastFrame = TimeSpan.Zero;
            var recovering = TimeSpan.Zero;
            long frames = 0, dropped = 0;
            var lines = new List<string>();
            // The stream's dropped count once a second, so a stall can say what came in the 10 s before it.
            var samples = new Queue<(TimeSpan At, int Dropped)>();
            var nextSample = TimeSpan.Zero;
            while (clock.Elapsed < span)
            {
                var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
                var now = clock.Elapsed;
                if (code is CMOSErrorCode.Success)
                {
                    frames++;
                    lastFrame = now;
                    if (now >= nextPause)
                    {
                        pauses.Enqueue((now, GC.GetTotalPauseDuration()));
                        while (now - pauses.Peek().At > TimeSpan.FromSeconds(3))
                        {
                            _ = pauses.Dequeue();
                        }

                        nextPause = now + TimeSpan.FromMilliseconds(100);
                    }

                    if (now >= nextSample)
                    {
                        samples.Enqueue((now, camera.TryGetDroppedFrames(out var d) ? d : -1));
                        while (now - samples.Peek().At > TimeSpan.FromSeconds(10.5))
                        {
                            _ = samples.Dequeue();
                        }

                        nextSample = now + TimeSpan.FromSeconds(1);
                    }

                    continue;
                }

                if (code is CMOSErrorCode.Timeout && now - lastFrame < SilentStallAfter)
                {
                    continue;
                }

                var latency = now - lastFrame;
                var gcBefore = pauses.Count > 0 ? (GC.GetTotalPauseDuration() - pauses.Peek().Paused).TotalMilliseconds : double.NaN;
                var gcSpan = pauses.Count > 0 ? (now - pauses.Peek().At).TotalSeconds : 0;
                var streamDropped = camera.TryGetDroppedFrames(out var sd) ? sd : -1;
                var before = streamDropped >= 0 && samples.Count > 0 && samples.Peek().Dropped >= 0 ? streamDropped - samples.Peek().Dropped : -1;
                if (streamDropped >= 0)
                {
                    dropped += streamDropped;
                }
                else
                {
                    cell.UnknownDrops++;
                }

                cell.Stalls++;
                if (before > 0)
                {
                    cell.Warned++;
                }

                var minutesSinceReset = SinceReset.Elapsed.TotalMinutes;
                var recoveryStarted = clock.Elapsed;
                camera = Recover(camera, cell, buffer, frameBytes, out var how);
                var gap = clock.Elapsed - recoveryStarted + latency;
                recovering += gap;
                cell.RecoverySeconds += gap.TotalSeconds;
                lines.Add($"  stall at {now.TotalSeconds:F1} s ({(code is CMOSErrorCode.Timeout ? "silent" : code.ToString())}, {latency.TotalSeconds:F2} s after the last frame, "
                    + $"{minutesSinceReset:F1} min after the last reset, {(before >= 0 ? before.ToString(CultureInfo.InvariantCulture) : "n/a")} dropped in the 10 s before, "
                    + $"GC paused {gcBefore:F0} ms in the {gcSpan:F1} s before it was seen): "
                    + $"{how}, streaming again {gap.TotalSeconds:F1} s after the last frame");
                lastFrame = clock.Elapsed;
                samples.Clear();
                nextSample = TimeSpan.Zero;
                pauses.Clear();
                nextPause = TimeSpan.Zero;
            }

            Volatile.Write(ref PressureOn, false);
            cell.Gen0 += GC.CollectionCount(0) - gen0;
            cell.Gen1 += GC.CollectionCount(1) - gen1;
            cell.Gen2 += GC.CollectionCount(2) - gen2;
            cell.GcPauseMs += (GC.GetTotalPauseDuration() - paused).TotalMilliseconds;

            if (camera.TryGetDroppedFrames(out var tail))
            {
                dropped += tail;
            }
            else
            {
                cell.UnknownDrops++;
            }

            var streamed = (clock.Elapsed - recovering).TotalSeconds;
            _ = camera.StopVideoCapture();
            cell.Seconds += streamed;
            cell.Frames += frames;
            cell.Dropped += dropped;
            Console.WriteLine($"round {round}, {cell.Label}: {frames} frames in {streamed:F1} s = {(streamed > 0 ? frames / streamed : 0):F1} fps, "
                + $"dropped {dropped}, stalls {lines.Count}, {SinceReset.Elapsed.TotalMinutes:F1} min after the last reset");
            foreach (var line in lines)
            {
                Console.WriteLine(line);
            }

            return camera;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Brings a stalled stream back by the cheapest step that works: stopped and started on the same
    /// handle, then closed and opened again, then reset. Each step must produce a frame within 3 s.
    /// </summary>
    private static ToupcamCamera Recover(ToupcamCamera camera, SoakCell cell, nint buffer, int frameBytes, out string how)
    {
        if (TryNudges)
        {
            // The speed level to its neighbour and back: a change of it takes 9 ms on a healthy stream.
            _ = camera.TryGetControlRange(CMOSControlType.BandwidthOverload, out var lowest, out _);
            _ = camera.SetControlValue(CMOSControlType.BandwidthOverload, cell.Speed > lowest ? cell.Speed - 1 : cell.Speed + 1);
            _ = camera.SetControlValue(CMOSControlType.BandwidthOverload, cell.Speed);
            if (FrameWithin(camera, buffer, frameBytes, TimeSpan.FromSeconds(2)))
            {
                cell.SpeedNudged++;
                how = "speed level nudged" + RestartHealthy(camera);
                return camera;
            }

            // The window 2 px and back: put_Roi on a healthy stream costs one frame.
            _ = camera.SetStartPosition(RoiX + 2, RoiY);
            _ = camera.SetStartPosition(RoiX, RoiY);
            if (FrameWithin(camera, buffer, frameBytes, TimeSpan.FromSeconds(2)))
            {
                cell.WindowNudged++;
                how = "window nudged" + RestartHealthy(camera);
                return camera;
            }
        }

        _ = camera.StopVideoCapture();
        if (camera.StartVideoCapture() is CMOSErrorCode.Success && FirstFrame(camera, buffer, frameBytes))
        {
            cell.Restarted++;
            how = "restarted on the same handle";
            return camera;
        }

        _ = camera.StopVideoCapture();
        _ = camera.Close();
        camera = OpenFresh();
        Configure(camera, false, cell.ExposureUs, RoiX, RoiY, cell.Speed);
        if (camera.StartVideoCapture() is CMOSErrorCode.Success && FirstFrame(camera, buffer, frameBytes))
        {
            cell.Reopened++;
            how = "closed and opened again";
            return camera;
        }

        _ = camera.StopVideoCapture();
        camera = ResetOnly(camera);
        Configure(camera, false, cell.ExposureUs, RoiX, RoiY, cell.Speed);
        if (camera.StartVideoCapture() is CMOSErrorCode.Success && FirstFrame(camera, buffer, frameBytes))
        {
            cell.Reset++;
            how = "reset";
            return camera;
        }

        _ = camera.StopVideoCapture();
        throw new InvalidOperationException($"{cell.Label}: no frame after a restart, a reopen and a reset");
    }

    /// <summary>
    /// Whether a frame arrives within <paramref name="span"/> on a stream the binding has already
    /// called stalled. It goes on answering the stall once its ring is empty, so this keeps asking
    /// rather than taking the first answer.
    /// </summary>
    private static bool FrameWithin(ToupcamCamera camera, nint buffer, int frameBytes, TimeSpan span)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < span)
        {
            if (camera.GetVideoData(buffer, frameBytes, 50) is CMOSErrorCode.Success)
            {
                return true;
            }

            Thread.Sleep(5);
        }

        return false;
    }

    /// <summary>
    /// Stops and starts a stream that has frames again, since the binding keeps answering the stall
    /// it saw until the stream is restarted; says what that cost.
    /// </summary>
    private static string RestartHealthy(ToupcamCamera camera)
    {
        var clock = Stopwatch.StartNew();
        _ = camera.StopVideoCapture();
        var started = camera.StartVideoCapture();
        return $" (then restarted to clear the stall, {started} in {clock.Elapsed.TotalMilliseconds:F0} ms)";
    }

    /// <summary>Waits up to 3 s for a started stream's first frame; false on any other answer.</summary>
    private static bool FirstFrame(ToupcamCamera camera, nint buffer, int frameBytes)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(3))
        {
            var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
            if (code is CMOSErrorCode.Success)
            {
                return true;
            }

            if (code is not CMOSErrorCode.Timeout)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Resets an open camera, waits for it to come back, and opens it again.</summary>
    private static ToupcamCamera ResetOnly(ToupcamCamera camera)
    {
        var reset = camera.ResetDevice();
        SinceReset.Restart();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < ReappearTimeout)
        {
            Thread.Sleep(200);
            if (Find() is { } found && found.Open())
            {
                return found;
            }
        }

        throw new InvalidOperationException($"the camera did not come back within {ReappearTimeout.TotalSeconds:F0} s of a reset ({reset})");
    }

    // ---- Streaming, as TianWen's loop does it ---------------------------------------------------------

    private sealed record StreamResult(
        long Frames,
        double Seconds,
        long Timeouts,
        int? Dropped,
        double? SdkFps,
        string? Stall,
        double StallLatency,
        double MeanAdu,
        double Bright,
        CMOSErrorCode StopCode,
        double StopMs)
    {
        public double Fps => Seconds > 0 ? Frames / Seconds : 0;
    }

    /// <summary>
    /// Starts the stream, reads it for <paramref name="settle"/> uncounted and then
    /// <paramref name="span"/> counted, with TianWen's 250 ms wait, and stops it. A stall is any answer
    /// but Success and Timeout, or nothing at all for <see cref="SilentStallAfter"/>.
    /// </summary>
    private static StreamResult Stream(ToupcamCamera camera, bool bits16, TimeSpan settle, TimeSpan span)
    {
        var frameBytes = RoiWidth * RoiHeight * (bits16 ? 2 : 1);
        var buffer = Marshal.AllocHGlobal(frameBytes);
        try
        {
            Check(camera.StartVideoCapture(), "start the stream");
            var clock = Stopwatch.StartNew();
            var lastFrame = TimeSpan.Zero;
            long frames = 0, timeouts = 0;
            string? stall = null;
            var latency = 0d;
            var end = settle + span;
            while (clock.Elapsed < end)
            {
                var code = camera.GetVideoData(buffer, frameBytes, FrameWaitMs);
                var now = clock.Elapsed;
                if (code is CMOSErrorCode.Success)
                {
                    lastFrame = now;
                    if (now >= settle)
                    {
                        frames++;
                    }
                }
                else if (code is CMOSErrorCode.Timeout)
                {
                    timeouts++;
                    if (now - lastFrame >= SilentStallAfter)
                    {
                        stall = "silent";
                        latency = (now - lastFrame).TotalSeconds;
                        break;
                    }
                }
                else
                {
                    stall = code.ToString();
                    latency = (now - lastFrame).TotalSeconds;
                    break;
                }
            }

            var counted = (Math.Min(clock.Elapsed.TotalSeconds, end.TotalSeconds) - settle.TotalSeconds);
            int? dropped = camera.TryGetDroppedFrames(out var d) ? d : null;
            var sdkFps = camera.SdkFrameRate;
            var mean = frames > 0 ? MeanAdu(buffer, bits16) : double.NaN;
            var bright = frames > 0 && !bits16 ? BrightestAdu(buffer) : double.NaN;
            var stopClock = Stopwatch.StartNew();
            var stopped = camera.StopVideoCapture();
            return new StreamResult(frames, Math.Max(0, counted), timeouts, dropped, sdkFps, stall, latency, mean, bright, stopped, stopClock.Elapsed.TotalMilliseconds);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>The window, depth, exposure and gain, and the speed level: <paramref name="speed"/>, or
    /// the top one as TianWen's video loop takes it (the whole bandwidth) when null.</summary>
    private static void Configure(ToupcamCamera camera, bool bits16, int exposureUs, int x, int y, int? speed = null)
    {
        Check(camera.SetROIFormat(RoiWidth, RoiHeight, 1, bits16 ? PixelDataFormat.RAW16 : PixelDataFormat.RAW8), "set the window size and format");
        Check(camera.SetStartPosition(x, y), "set the window start");
        Check(camera.SetControlValue(CMOSControlType.Exposure, exposureUs), "set the exposure");
        Check(camera.SetControlValue(CMOSControlType.Gain, Gain), "set the gain");
        if (camera.TryGetControlRange(CMOSControlType.BandwidthOverload, out _, out var most))
        {
            Check(camera.SetControlValue(CMOSControlType.BandwidthOverload, speed ?? most), "set the speed level");
        }
    }

    private static ToupcamCamera? Find()
    {
        foreach (var camera in new DeviceIterator())
        {
            if (camera.Brand == ToupcamBrand.ToupTek)
            {
                return camera;
            }
        }

        return null;
    }

    private static ToupcamCamera OpenFresh()
    {
        if (Find() is { } camera && camera.Open())
        {
            return camera;
        }

        throw new InvalidOperationException("could not open the ToupTek camera");
    }

    private static unsafe double MeanAdu(nint buffer, bool bits16)
    {
        double sum = 0;
        var count = RoiWidth * RoiHeight;
        if (bits16)
        {
            var pixels = new ReadOnlySpan<ushort>((void*)buffer, count);
            foreach (var p in pixels)
            {
                sum += p;
            }
        }
        else
        {
            var pixels = new ReadOnlySpan<byte>((void*)buffer, count);
            foreach (var p in pixels)
            {
                sum += p;
            }
        }

        return sum / count;
    }

    /// <summary>The mean of the brightest 0.1 percent of an 8-bit frame: its hot pixels, when capped.</summary>
    private static unsafe double BrightestAdu(nint buffer)
    {
        var histogram = new long[256];
        var count = RoiWidth * RoiHeight;
        foreach (var p in new ReadOnlySpan<byte>((void*)buffer, count))
        {
            histogram[p]++;
        }

        var wanted = Math.Max(1, count / 1000);
        long taken = 0;
        double sum = 0;
        for (var value = 255; value >= 0 && taken < wanted; value--)
        {
            var take = Math.Min(histogram[value], wanted - taken);
            sum += take * value;
            taken += take;
        }

        return sum / taken;
    }

    private static void Check(CMOSErrorCode code, string what)
    {
        if (code is not CMOSErrorCode.Success)
        {
            throw new InvalidOperationException($"could not {what}: {code}");
        }
    }

    private static string Describe(StreamResult result)
        => result.Stall is null ? "" : $" ({result.Stall}, {result.StallLatency:F2} s after the last frame)";

    private static string Format(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "n/a";

    private static string Format(double? value) => value is { } v ? v.ToString("F1", CultureInfo.InvariantCulture) : "n/a";

    private static int IntOption(string[] args, string name, int fallback)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var value) ? value : fallback;
    }
}
