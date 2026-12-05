using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VarlatchKit;

/// <summary>
/// A job object that ends every process in it when the app's handle to it
/// closes, which happens when the app exits in any way. Processes the CLI
/// starts join it too, unless the CLI starts one outside it on purpose
/// (<c>CREATE_BREAKAWAY_FROM_JOB</c>), which the job allows: the browser
/// <c>varlatch browser open</c> starts must outlive the app (ADR-0073).
/// </summary>
internal sealed partial class JobObject
{
    public static JobObject Shared { get; } = new();

    private readonly IntPtr handle;

    private JobObject()
    {
        // Windows only; elsewhere (the tests on another OS) there is no job.
        if (!OperatingSystem.IsWindows()) return;
        handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = Limits;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            SetInformationJobObject(handle, JobObjectExtendedLimitInformation, pointer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    /// <summary>Best effort: a process that cannot join still runs.</summary>
    public void Add(Process process)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            AssignProcessToJobObject(handle, process.Handle);
        }
        catch (InvalidOperationException)
        {
            // Exited already.
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x0800;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    /// <summary>
    /// Ends everything in the job with the app; a process created with
    /// <c>CREATE_BREAKAWAY_FROM_JOB</c> starts outside it. A process created
    /// without that flag still joins, so a sign-in still ends with the app.
    /// </summary>
    internal const uint Limits = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK;

    /// <summary>The limits the job really has, for the tests; null without a job.</summary>
    internal uint? QueryLimits()
    {
        if (handle == IntPtr.Zero) return null;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(handle, JobObjectExtendedLimitInformation, pointer, (uint)size, IntPtr.Zero)) return null;
            return Marshal.PtrToStructure<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(pointer).BasicLimitInformation.LimitFlags;
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length, IntPtr returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
