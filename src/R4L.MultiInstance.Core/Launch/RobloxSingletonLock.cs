using System.Runtime.InteropServices;

namespace R4L.MultiInstance.Core.Launch;

/// <summary>
/// Holds the name Roblox uses for its single-instance event. Roblox's client creates an event named
/// ROBLOX_singletonEvent when it starts; while any non-event object with that exact name exists, its
/// CreateEventW fails with ERROR_INVALID_HANDLE and the client keeps running as an extra instance.
/// Creating a never-owned mutex with that name does the job (the same trick RoALT uses). A mutex,
/// semaphore, waitable timer or file mapping already holding the name is accepted as-is because it
/// blocks Roblox the same way. No handle is ever released as a mutex: we only close it on dispose.
/// </summary>
public sealed class RobloxSingletonLock : IDisposable
{
    public const string DefaultName = "ROBLOX_singletonEvent";

    private const uint Synchronize = 0x00100000;
    private const uint FileMapRead = 0x0004;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidHandle = 6;

    private IntPtr _handle;

    private RobloxSingletonLock(string name, IntPtr handle)
    {
        Name = name;
        _handle = handle;
    }

    public string Name { get; }
    public bool IsHeld => _handle != IntPtr.Zero;

    public static RobloxSingletonLock Acquire(string name = DefaultName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A singleton object name is required.", nameof(name));
        }

        IntPtr mutex = CreateMutexW(IntPtr.Zero, false, name);
        if (mutex != IntPtr.Zero)
        {
            // New mutex, or ERROR_ALREADY_EXISTS from another tool's mutex. Both block Roblox's CreateEventW.
            return new RobloxSingletonLock(name, mutex);
        }

        int error = Marshal.GetLastWin32Error();
        if (error == ErrorInvalidHandle)
        {
            // The name exists but is not a mutex (normally Roblox's Event). A semaphore, timer or
            // file mapping with the name also makes Roblox's CreateEventW fail, so holding it is fine.
            IntPtr blocking = OpenSemaphoreW(Synchronize, false, name);
            if (blocking == IntPtr.Zero)
            {
                blocking = OpenWaitableTimerW(Synchronize, false, name);
            }

            if (blocking == IntPtr.Zero)
            {
                blocking = OpenFileMappingW(FileMapRead, false, name);
            }

            if (blocking != IntPtr.Zero)
            {
                return new RobloxSingletonLock(name, blocking);
            }

            IntPtr existingEvent = OpenEventW(Synchronize, false, name);
            if (existingEvent != IntPtr.Zero)
            {
                CloseHandle(existingEvent);
                throw AlreadyRunning();
            }

            int eventError = Marshal.GetLastWin32Error();
            if (eventError == ErrorAccessDenied)
            {
                throw Elevated();
            }

            // Windows reports ERROR_INVALID_HANDLE before checking access, so an Event belongs to Roblox.
            throw AlreadyRunning();
        }

        if (error == ErrorAccessDenied)
        {
            // An elevated tool already holds a mutex with this name; keeping it open blocks Roblox too.
            IntPtr existingMutex = OpenMutexW(Synchronize, false, name);
            if (existingMutex != IntPtr.Zero)
            {
                return new RobloxSingletonLock(name, existingMutex);
            }

            throw Elevated();
        }

        throw new RobloxLaunchException(
            RobloxLaunchErrorKind.LockUnavailable,
            $"Couldn't set up multi-instance (Windows error {error}). Try again.");
    }

    public void Dispose()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    private static RobloxLaunchException AlreadyRunning() => new(
        RobloxLaunchErrorKind.RobloxAlreadyRunning,
        "Roblox is already running. Close Roblox (including its tray icon), then click Launch again.");

    private static RobloxLaunchException Elevated() => new(
        RobloxLaunchErrorKind.LockElevated,
        "Roblox's lock belongs to a program running as administrator. Close Roblox (including its tray icon), or run this app as administrator, then try again.");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenMutexW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenEventW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSemaphoreW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenWaitableTimerW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
