// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Core.Memory;

/// <summary>
/// Bench-only probe for the no-GC region profile (never in a PR): per-newPayload timestamps, process counters and
/// runtime GC events, printed to stdout as one <c>GCPROF</c> line per payload and per forced collection.
/// </summary>
public static partial class GcProf
{
    private const int MaxEvents = 8192;
    private static readonly bool IsLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    private static readonly double UsPerTick = 1_000_000.0 / Stopwatch.Frequency;
    private static readonly double SwTicksPerDtTick = Stopwatch.Frequency / (double)TimeSpan.TicksPerSecond;
    private static readonly ConcurrentQueue<GcEvent> Events = new();
    private static Snap _lastRequest;
    private static Snap _lastBody;
    private static volatile Payload? _current;
    private static GcEventListener? _listener;
    private static int _initialized;
    private static long _anchorDateTicks;
    private static long _anchorStopwatch;
    private static long _collectStart;
    private static long _collectEnd;
    private static long _trimEnd;

    [LibraryImport("libc", EntryPoint = "getrusage")]
    private static partial int GetRUsage(int who, out RUsage usage);

#pragma warning disable CS0649, CS0169
    [StructLayout(LayoutKind.Sequential)]
    private struct RUsage
    {
        public long UserSec;
        public long UserUsec;
        public long SysSec;
        public long SysUsec;
        public long MaxRss;
        public long IxRss;
        public long IdRss;
        public long IsRss;
        public long MinFlt;
        public long MajFlt;
        public long NSwap;
        public long InBlock;
        public long OuBlock;
        public long MsgSnd;
        public long MsgRcv;
        public long NSignals;
        public long NvCsw;
        public long NivCsw;
    }
#pragma warning restore CS0649, CS0169

    /// <summary>Process-wide counters at one moment.</summary>
    public struct Snap
    {
        public long Ts;
        public long MinFlt;
        public long MajFlt;
        public long UserUs;
        public long SysUs;
        public long VolCsw;
        public long InvCsw;
        public long PauseTicks;
        public int Gen0;
        public int Gen1;
        public int Gen2;
        public long Allocated;
    }

    /// <summary>One newPayload request, from the HTTP request start to the region's end.</summary>
    public sealed class Payload
    {
        public ulong Number;
        public ulong GasUsed;
        public int Transactions;
        public Snap Request;
        public Snap Body;
        public Snap Entry;
        public long RegionQueued;
        public Snap EntryStart;
        public long EntryLocked;
        public Snap EntryEnd;
        public int EntryResult = -1;
        public int EntryThread;
        public Snap ProcessingStart;
        public Snap ProcessingEnd;
        public long Handled;
        public Snap Written;
        public Snap Completed;
        public long CommitDone;
        public long Disposed;
        public long EndStart;
        public long EndEnd;
    }

    private readonly record struct GcEvent(long Ts, byte Kind, uint Count, uint Depth, uint Reason, uint Type);

    private const byte SuspendBegin = 1;
    private const byte SuspendEnd = 2;
    private const byte GcStart = 3;
    private const byte GcEnd = 4;
    private const byte RestartBegin = 5;
    private const byte RestartEnd = 6;

    /// <summary>The keeper variant under test, from <c>GCPROF_MODE</c> or the bench branch's default.</summary>
    /// <remarks>on: unchanged; skip: no region entry, post-block collection kept; prearm: region entered in idle after
    /// the post-block collection and adopted by the next payload; recommit: enter and end a region after every post-block
    /// collection; small: a 128 MB budget (96 MB SOH + 32 MB LOH) instead of 576 MB.</remarks>
    public static readonly string Mode = Environment.GetEnvironmentVariable("GCPROF_MODE") is { Length: > 0 } mode ? mode : DefaultMode;
    private const string DefaultMode = "recommit";
    public static readonly bool SkipEntry = IsMode("skip");
    public static readonly bool Prearm = IsMode("prearm");
    public static readonly bool RecommitAlways = IsMode("recommit");
    public static readonly bool SmallBudget = IsMode("small");

    private static bool IsMode(string name) => string.Equals(Mode, name, StringComparison.Ordinal);

    public static Payload? Current => _current;

    public static bool ListenerActive => _listener is not null;

    public static void Init()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
        _anchorDateTicks = DateTime.UtcNow.Ticks;
        _anchorStopwatch = Stopwatch.GetTimestamp();
        try
        {
            _listener = new GcEventListener();
        }
        catch (Exception e)
        {
            Console.Out.WriteLine($"GCPROF listener failed: {e.Message}");
        }

        StringBuilder sb = new("GCPROF init");
        sb.Append(CultureInfo.InvariantCulture, $" mode={Mode} freq={Stopwatch.Frequency} linux={IsLinux} server={GCSettings.IsServerGC} latency={GCSettings.LatencyMode} cpus={Environment.ProcessorCount} listener={ListenerActive}");
        foreach (KeyValuePair<string, object> kv in GC.GetConfigurationVariables())
        {
            sb.Append(CultureInfo.InvariantCulture, $" {kv.Key}={kv.Value}");
        }
        Console.Out.WriteLine(sb.ToString());
    }

    public static Snap Take()
    {
        Snap s = default;
        s.Ts = Stopwatch.GetTimestamp();
        if (IsLinux && GetRUsage(0, out RUsage u) == 0)
        {
            s.MinFlt = u.MinFlt;
            s.MajFlt = u.MajFlt;
            s.UserUs = u.UserSec * 1_000_000 + u.UserUsec;
            s.SysUs = u.SysSec * 1_000_000 + u.SysUsec;
            s.VolCsw = u.NvCsw;
            s.InvCsw = u.NivCsw;
        }
        s.PauseTicks = GC.GetTotalPauseDuration().Ticks;
        s.Gen0 = GC.CollectionCount(0);
        s.Gen1 = GC.CollectionCount(1);
        s.Gen2 = GC.CollectionCount(2);
        s.Allocated = GC.GetTotalAllocatedBytes(false);
        return s;
    }

    public static void OnEngineRequestStart()
    {
        if (_initialized == 0) Init();
        _lastRequest = Take();
        _lastBody = default;
    }

    public static void OnEngineBodyRead() => _lastBody = Take();

    public static void OnNewPayload(ulong number, ulong gasUsed, int transactions)
    {
        Snap entry = Take();
        _current = new Payload
        {
            Number = number,
            GasUsed = gasUsed,
            Transactions = transactions,
            Request = _lastRequest,
            Body = _lastBody,
            Entry = entry,
        };
    }

    public static void MarkRegionQueued()
    {
        Payload? p = _current;
        if (p is not null) p.RegionQueued = Stopwatch.GetTimestamp();
    }

    public static void OnRegionEntry(Payload? p, in Snap start, long locked, in Snap end, bool started)
    {
        if (p is null) return;
        p.EntryStart = start;
        p.EntryLocked = locked;
        p.EntryEnd = end;
        p.EntryResult = started ? 1 : 0;
        p.EntryThread = Environment.CurrentManagedThreadId;
    }

    /// <summary>Marks the current payload as running in a region entered before it arrived (prearm).</summary>
    public static void MarkAdopted()
    {
        Payload? p = _current;
        if (p is not null) p.EntryResult = 2;
    }

    /// <summary>Marks the current payload as eligible but sent no region entry (skip).</summary>
    public static void MarkSkipped()
    {
        Payload? p = _current;
        if (p is not null) p.EntryResult = 3;
    }

    public static void OnProcessingStart()
    {
        Payload? p = _current;
        if (p is not null && p.ProcessingStart.Ts == 0) p.ProcessingStart = Take();
    }

    public static void OnProcessingEnd()
    {
        Payload? p = _current;
        if (p is not null && p.ProcessingEnd.Ts == 0) p.ProcessingEnd = Take();
    }

    public static void MarkHandled()
    {
        Payload? p = _current;
        if (p is not null) p.Handled = Stopwatch.GetTimestamp();
    }

    public static void OnNewPayloadWritten()
    {
        Payload? p = _current;
        if (p is not null && p.Written.Ts == 0) p.Written = Take();
    }

    public static void OnEngineRequestCompleted()
    {
        Payload? p = _current;
        if (p is null || p.Written.Ts == 0 || p.Completed.Ts != 0) return;
        p.Completed = Take();
        _ = PrintPayloadLaterAsync(p);
    }

    public static void MarkCommitDone()
    {
        Payload? p = _current;
        if (p is not null) p.CommitDone = Stopwatch.GetTimestamp();
    }

    public static void MarkDisposed()
    {
        Payload? p = _current;
        if (p is not null) p.Disposed = Stopwatch.GetTimestamp();
    }

    public static void OnRegionEnd(long start, long end)
    {
        Payload? p = _current;
        if (p is null) return;
        p.EndStart = start;
        p.EndEnd = end;
    }

    public static void OnCollectTimes(long collectStart, long collectEnd, long trimEnd)
    {
        _collectStart = collectStart;
        _collectEnd = collectEnd;
        _trimEnd = trimEnd;
    }

    public static void OnForcedCollection(in Snap start, in Snap end, int generation, GCCollectionMode mode, bool blocking, bool compacting, bool trim)
    {
        long collectStart = _collectStart;
        long collectEnd = _collectEnd;
        long trimEnd = _trimEnd;
        Snap s = start;
        Snap e = end;
        Payload? p = _current;
        _ = PrintCollectionLaterAsync(s, e, collectStart, collectEnd, trimEnd, generation, mode, blocking, compacting, trim, p);
    }

    private static async Task PrintPayloadLaterAsync(Payload p)
    {
        await Task.Delay(1000).ConfigureAwait(false);
        try
        {
            Console.Out.WriteLine(FormatPayload(p));
        }
        catch (Exception e)
        {
            Console.Out.WriteLine($"GCPROF print failed: {e.Message}");
        }
    }

    private static async Task PrintCollectionLaterAsync(Snap s, Snap e, long collectStart, long collectEnd, long trimEnd,
        int generation, GCCollectionMode mode, bool blocking, bool compacting, bool trim, Payload? p)
    {
        await Task.Delay(500).ConfigureAwait(false);
        try
        {
            StringBuilder sb = new("GCPROF gc");
            sb.Append(CultureInfo.InvariantCulture, $" n={(p is null ? 0 : p.Number)} gen={generation} mode={mode} blocking={(blocking ? 1 : 0)} compacting={(compacting ? 1 : 0)} trim={(trim ? 1 : 0)}");
            long since = p is null || p.Completed.Ts == 0 ? -1 : Us(p.Completed.Ts, s.Ts);
            sb.Append(CultureInfo.InvariantCulture, $" since_done_us={since} total_us={Us(s.Ts, e.Ts)} collect_us={Us(collectStart, collectEnd)} trim_us={Us(collectEnd, trimEnd)}");
            AppendDelta(sb, "all", s, e);
            AppendMemory(sb);
            AppendEvents(sb, s.Ts - Ticks(200), e.Ts + Ticks(200), s.Ts);
            Console.Out.WriteLine(sb.ToString());
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine($"GCPROF print failed: {ex.Message}");
        }
    }

    private static string FormatPayload(Payload p)
    {
        long t0 = p.Request.Ts != 0 ? p.Request.Ts : p.Entry.Ts;
        StringBuilder sb = new("GCPROF np");
        sb.Append(CultureInfo.InvariantCulture, $" n={p.Number} gas={p.GasUsed} txs={p.Transactions} er={p.EntryResult} et={p.EntryThread} req={(p.Request.Ts != 0 ? 1 : 0)}");
        sb.Append(CultureInfo.InvariantCulture, $" t body={Rel(t0, p.Body.Ts)} np={Rel(t0, p.Entry.Ts)} rq={Rel(t0, p.RegionQueued)} es={Rel(t0, p.EntryStart.Ts)} el={Rel(t0, p.EntryLocked)} ee={Rel(t0, p.EntryEnd.Ts)}");
        sb.Append(CultureInfo.InvariantCulture, $" ps={Rel(t0, p.ProcessingStart.Ts)} pe={Rel(t0, p.ProcessingEnd.Ts)} hd={Rel(t0, p.Handled)} wr={Rel(t0, p.Written.Ts)} dn={Rel(t0, p.Completed.Ts)}");
        sb.Append(CultureInfo.InvariantCulture, $" cd={Rel(t0, p.CommitDone)} ds={Rel(t0, p.Disposed)} xs={Rel(t0, p.EndStart)} xe={Rel(t0, p.EndEnd)}");
        Snap request = p.Request.Ts != 0 ? p.Request : p.Entry;
        AppendDelta(sb, "s1", request, p.Entry);
        AppendDelta(sb, "s2", p.Entry, p.ProcessingStart);
        AppendDelta(sb, "s3", p.ProcessingStart, p.ProcessingEnd);
        AppendDelta(sb, "s4", p.ProcessingEnd, p.Written);
        AppendDelta(sb, "s5", p.Written, p.Completed);
        AppendDelta(sb, "se", p.EntryStart, p.EntryEnd);
        AppendMemory(sb);
        long windowEnd = Math.Max(p.Completed.Ts, Math.Max(p.Disposed, p.EndEnd));
        AppendEvents(sb, t0 - Ticks(200), windowEnd + Ticks(200), t0);
        return sb.ToString();
    }

    private static void AppendDelta(StringBuilder sb, string name, in Snap a, in Snap b)
    {
        if (a.Ts == 0 || b.Ts == 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" {name}=na");
            return;
        }

        sb.Append(CultureInfo.InvariantCulture,
            $" {name}={Us(a.Ts, b.Ts)},{b.MinFlt - a.MinFlt},{b.MajFlt - a.MajFlt},{b.UserUs - a.UserUs},{b.SysUs - a.SysUs},{b.VolCsw - a.VolCsw},{b.InvCsw - a.InvCsw},{(b.PauseTicks - a.PauseTicks) / 10},{b.Gen0 - a.Gen0}.{b.Gen1 - a.Gen1}.{b.Gen2 - a.Gen2},{(b.Allocated - a.Allocated) / 1024}");
    }

    private static void AppendMemory(StringBuilder sb)
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long rssMb = -1;
        if (IsLinux)
        {
            try
            {
                string[] statm = File.ReadAllText("/proc/self/statm").Split(' ');
                rssMb = long.Parse(statm[1], CultureInfo.InvariantCulture) * Environment.SystemPageSize / (1024 * 1024);
            }
            catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException or IndexOutOfRangeException)
            {
                rssMb = -2;
            }
        }

        sb.Append(CultureInfo.InvariantCulture,
            $" mem=gc{info.Index}:g{info.Generation}:committed{info.TotalCommittedBytes >> 20}:heap{info.HeapSizeBytes >> 20}:frag{info.FragmentedBytes >> 20}:promoted{info.PromotedBytes >> 20}:gen0after{(info.GenerationInfo.Length > 0 ? info.GenerationInfo[0].SizeAfterBytes >> 20 : -1)}:rss{rssMb}");
    }

    private static void AppendEvents(StringBuilder sb, long from, long to, long t0)
    {
        List<GcEvent> window = [];
        foreach (GcEvent e in Events)
        {
            if (e.Ts >= from && e.Ts <= to) window.Add(e);
        }
        window.Sort(static (a, b) => a.Ts.CompareTo(b.Ts));

        sb.Append(CultureInfo.InvariantCulture, $" ev={window.Count}");
        long suspendBegin = 0;
        long suspendUs = 0;
        foreach (GcEvent e in window)
        {
            switch (e.Kind)
            {
                case SuspendBegin:
                    suspendBegin = e.Ts;
                    sb.Append(CultureInfo.InvariantCulture, $" [sb{Rel(t0, e.Ts)}/r{e.Reason}");
                    break;
                case SuspendEnd:
                    suspendUs = suspendBegin == 0 ? -1 : Us(suspendBegin, e.Ts);
                    sb.Append(CultureInfo.InvariantCulture, $" su{suspendUs}");
                    break;
                case GcStart:
                    sb.Append(CultureInfo.InvariantCulture, $" gs{Rel(t0, e.Ts)}#{e.Count}/d{e.Depth}/r{e.Reason}/t{e.Type}");
                    break;
                case GcEnd:
                    sb.Append(CultureInfo.InvariantCulture, $" ge{Rel(t0, e.Ts)}#{e.Count}");
                    break;
                case RestartBegin:
                    sb.Append(CultureInfo.InvariantCulture, $" rb{Rel(t0, e.Ts)}");
                    break;
                case RestartEnd:
                    sb.Append(CultureInfo.InvariantCulture, $" re{Rel(t0, e.Ts)} pause{(suspendBegin == 0 ? -1 : Us(suspendBegin, e.Ts))}]");
                    suspendBegin = 0;
                    break;
            }
        }
    }

    private static long Ticks(int us) => (long)(us / UsPerTick);

    private static long Us(long from, long to) => from == 0 || to == 0 ? -1 : (long)((to - from) * UsPerTick);

    private static long Rel(long t0, long ts) => t0 == 0 || ts == 0 ? -1 : (long)((ts - t0) * UsPerTick);

    private static void OnGcEvent(EventWrittenEventArgs e)
    {
        string? name = e.EventName;
        if (name is null) return;
        byte kind =
            name.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal) ? SuspendBegin
            : name.StartsWith("GCSuspendEEEnd", StringComparison.Ordinal) ? SuspendEnd
            : name.StartsWith("GCStart", StringComparison.Ordinal) ? GcStart
            : name.StartsWith("GCEnd", StringComparison.Ordinal) ? GcEnd
            : name.StartsWith("GCRestartEEBegin", StringComparison.Ordinal) ? RestartBegin
            : name.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) ? RestartEnd
            : (byte)0;
        if (kind == 0) return;

        long ts = _anchorStopwatch + (long)((e.TimeStamp.Ticks - _anchorDateTicks) * SwTicksPerDtTick);
        uint count = 0;
        uint depth = 0;
        uint reason = 0;
        uint type = 0;
        if (e.Payload is { } payload && e.PayloadNames is { } names)
        {
            for (int i = 0; i < names.Count && i < payload.Count; i++)
            {
                uint value = payload[i] switch
                {
                    uint u => u,
                    int n => (uint)n,
                    ushort us => us,
                    _ => 0,
                };
                switch (names[i])
                {
                    case "Count": count = value; break;
                    case "Depth": depth = value; break;
                    case "Reason": reason = value; break;
                    case "Type": type = value; break;
                }
            }
        }

        Events.Enqueue(new GcEvent(ts, kind, count, depth, reason, type));
        while (Events.Count > MaxEvents && Events.TryDequeue(out _)) { }
    }

    private sealed class GcEventListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)1);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => OnGcEvent(eventData);
    }
}
