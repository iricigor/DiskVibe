namespace DiskVibe;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains(CopilotProcess.LaunchArgument))
        {
            try { return CopilotProcess.Run(args); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
            {
                string detail = ex is System.ComponentModel.Win32Exception native
                    ? $"{ex.Message} (Windows error {native.NativeErrorCode}: {new System.ComponentModel.Win32Exception(native.NativeErrorCode).Message})"
                    : ex.Message;
                Console.Error.WriteLine($"Copilot could not be started without administrator privileges. {detail} " +
                    "Restart DiskVibe without administrator access to use Copilot. Nothing was sent.");
                return 1;
            }
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
