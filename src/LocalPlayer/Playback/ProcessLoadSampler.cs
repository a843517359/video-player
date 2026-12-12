using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LocalPlayer.Playback;

internal readonly record struct ProcessLoad(double? Cpu, double? Gpu);

/// <summary>Sample only while the non-modal performance window is visible.</summary>
internal sealed class ProcessLoadSampler : IDisposable
{
    private readonly string _gpuPrefix = $"pid_{Environment.ProcessId}_";
    private long _timestamp;
    private TimeSpan _cpu;
    private PdhQuery? _query;
    private IntPtr _counter;
    private bool _gpuUnavailable;

    public ProcessLoad Read()
    {
        double? cpu = null;
        try
        {
            using var process = Process.GetCurrentProcess();
            var cpuTime = process.TotalProcessorTime;
            var now = Stopwatch.GetTimestamp();
            if (_timestamp != 0 && now > _timestamp)
                cpu = Math.Clamp((cpuTime - _cpu).TotalSeconds * 100 /
                    (Stopwatch.GetElapsedTime(_timestamp, now).TotalSeconds * Environment.ProcessorCount), 0, 100);
            _timestamp = now;
            _cpu = cpuTime;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        if (_gpuUnavailable) return new(cpu, null);
        try { return new(cpu, ReadGpu()); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception)
        {
            _gpuUnavailable = true;
            return new(cpu, null);
        }
    }

    private double? ReadGpu()
    {
        if (_query is null)
        {
            if (PdhOpenQueryW(null, 0, out _query) != 0 ||
                PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0)
            {
                _gpuUnavailable = true;
                return null;
            }
            PdhCollectQueryData(_query); // Rate counters need a previous sample.
            return null;
        }
        if (PdhCollectQueryData(_query) != 0) return null;
        const uint moreData = 0x800007D2, asDouble = 0x00000200;
        uint bytes = 0;
        if (PdhGetFormattedCounterArrayW(_counter, asDouble, ref bytes, out _, IntPtr.Zero) != moreData ||
            bytes == 0 || bytes > 16 * 1024 * 1024) return null;
        var buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (PdhGetFormattedCounterArrayW(_counter, asDouble, ref bytes, out var count, buffer) != 0) return null;
            double? maximum = null;
            var stride = Marshal.SizeOf<CounterItem>();
            if (count > bytes / stride) return null;
            // A process may span multiple engines, and summing their percentages
            // can exceed 100%. Display only this process's busiest engine.
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, index * stride));
                if (item.Status > 1 || !double.IsFinite(item.Value) ||
                    Marshal.PtrToStringUni(item.Name)?.StartsWith(_gpuPrefix, StringComparison.OrdinalIgnoreCase) != true) continue;
                maximum = Math.Max(maximum ?? 0, Math.Clamp(item.Value, 0, 100));
            }
            return maximum;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose() => _query?.Dispose();

    // Win64 PDH_FMT_COUNTERVALUE_ITEM_W: LPWSTR, DWORD CStatus, aligned double.
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public uint Status;
        public double Value;
    }

    private sealed class PdhQuery : SafeHandleZeroOrMinusOneIsInvalid
    {
        public PdhQuery() : base(true) { }
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, nuint context, out PdhQuery query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(PdhQuery query, string path, nuint context, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(PdhQuery query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bytes,
        out uint count, IntPtr data);
}
