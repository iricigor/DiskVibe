using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Copilot;
using Microsoft.Win32.SafeHandles;

namespace DiskVibe;

/// <summary>Stdio-preserving launcher: only the Copilot child loses elevation, not the scanner.</summary>
internal static class CopilotProcess
{
    internal const string LaunchArgument = "--diskvibe-copilot";
    private const uint TokenQuery = 0x0008;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint Infinite = 0xffffffff;

    internal static RuntimeConnection CreateConnection(string cli, IReadOnlyDictionary<string, string> environment, string workingDirectory)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the DiskVibe launcher.");
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
            host = Path.Combine(AppContext.BaseDirectory, "DiskVibe.exe");
        return RuntimeConnection.ForSpawnedStdio(host, [LaunchArgument, cli], environment, workingDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"));
    }

    internal static int Run(string[] args)
    {
        int marker = Array.IndexOf(args, LaunchArgument);
        if (marker < 0 || marker + 1 >= args.Length || args.Count(a => a == LaunchArgument) != 1
            || !Path.IsPathFullyQualified(args[marker + 1]) || !File.Exists(args[marker + 1]))
            throw new ArgumentException("The Copilot executable must be an existing absolute path.");

        string executable = args[marker + 1];
        var commandLine = new StringBuilder(QuoteArgument(executable));
        for (int i = 0; i < args.Length; i++)
            if (i != marker && i != marker + 1)
                commandLine.Append(' ').Append(QuoteArgument(args[i]));

        using var current = Process.GetCurrentProcess();
        using var token = OpenToken(current.Handle);
        SafeAccessTokenHandle? limited = null;
        IntPtr environment = IntPtr.Zero;
        try
        {
            if (IsElevated(token))
                limited = GetDesktopToken(token);

            using var input = DuplicateStandardHandle(-10);
            using var output = DuplicateStandardHandle(-11);
            using var error = DuplicateStandardHandle(-12);
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Flags = 0x00000100, // STARTF_USESTDHANDLES: preserve the SDK's private stdio transport.
                Input = input.DangerousGetHandle(),
                Output = output.DangerousGetHandle(),
                Error = error.DangerousGetHandle()
            };
            string block = string.Join('\0', Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .OrderBy(e => (string)e.Key, StringComparer.OrdinalIgnoreCase).Select(e => $"{e.Key}={e.Value}")) + "\0\0";
            environment = Marshal.StringToHGlobalUni(block);
            const uint flags = CreateSuspended | CreateNoWindow | 0x00000400; // CREATE_UNICODE_ENVIRONMENT
            bool started = limited is null
                ? CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags,
                    environment, Environment.CurrentDirectory, ref startup, out var process)
                : CreateProcessWithToken(limited, 0, executable, commandLine, flags,
                    environment, Environment.CurrentDirectory, ref startup, out process);
            if (!started)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Windows refused the unelevated Copilot launch in '{Environment.CurrentDirectory}'.");

            using var child = new SafeProcessHandle(process.Process, true);
            using var thread = new SafeFileHandle(process.Thread, true);
            bool exited = false;
            try
            {
                // Check the actual child before its first instruction, not just the requested token.
                using var childToken = OpenToken(child.DangerousGetHandle());
                if (IsElevated(childToken))
                    throw new InvalidOperationException("Copilot's process token still has administrator privileges.");
                if (ResumeThread(thread) == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not start the unelevated Copilot thread.");
                if (WaitForSingleObject(child, Infinite) != 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not wait for Copilot to exit.");
                exited = true;
                if (!GetExitCodeProcess(child, out uint exitCode))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read Copilot's exit status.");
                return unchecked((int)exitCode);
            }
            finally
            {
                if (!exited && !TerminateProcess(child, 1))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not terminate the rejected Copilot process.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(environment);
            limited?.Dispose();
        }
    }

    private static SafeAccessTokenHandle OpenToken(IntPtr process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot verify process administrator privileges.");
        return token;
    }

    private static SafeAccessTokenHandle GetDesktopToken(SafeAccessTokenHandle currentToken)
    {
        IntPtr window = GetShellWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out int processId) == 0)
            throw new InvalidOperationException("No unelevated Windows desktop is available.");
        using var shell = Process.GetProcessById(processId);
        if (!OpenProcessToken(shell.Handle, 0x000b, out var shellToken))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot access the Windows desktop's user token.");
        using (shellToken)
        {
            using var currentUser = new WindowsIdentity(currentToken.DangerousGetHandle());
            using var desktopUser = new WindowsIdentity(shellToken.DangerousGetHandle());
            if (currentUser.User is null || desktopUser.User is null || !currentUser.User.Equals(desktopUser.User) || IsElevated(shellToken))
                throw new InvalidOperationException("The Windows desktop must belong to the same user and run without administrator privileges.");
            // Linked UAC tokens can be identification-only. Use a copy of the desktop's primary token.
            if (!DuplicateTokenEx(shellToken, 0x02000000, IntPtr.Zero, 2, 1, out var primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot duplicate the unelevated desktop token.");
            return primary;
        }
    }

    private static bool IsElevated(SafeAccessTokenHandle token)
    {
        if (!GetTokenInformation(token, 20, out int elevated, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot verify token administrator privileges.");
        return elevated != 0;
    }

    private static SafeFileHandle DuplicateStandardHandle(int kind)
    {
        IntPtr process = GetCurrentProcess();
        if (!DuplicateHandle(process, GetStdHandle(kind), process, out var duplicate, 0, true, 2))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot pass Copilot's stdio transport to the unelevated process.");
        return duplicate;
    }

    private static string QuoteArgument(string value)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int information, int size, out int returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int level, int type,
        out SafeAccessTokenHandle duplicate);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithTokenW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithToken(SafeAccessTokenHandle token, uint logonFlags, string application, StringBuilder commandLine, uint flags,
        IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processSecurity,
        IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment,
        string directory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
