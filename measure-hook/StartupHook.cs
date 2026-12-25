// Stands for an app that loads the runtime from its own folder before anything else.
internal class StartupHook
{
    public static void Initialize()
    {
        var folder = Environment.GetEnvironmentVariable("VCRT_PRELOAD");
        if (string.IsNullOrEmpty(folder)) return;
        foreach (var name in new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll", "vcomp140.dll" })
            if (File.Exists(Path.Combine(folder, name))) System.Runtime.InteropServices.NativeLibrary.TryLoad(Path.Combine(folder, name), out _);
    }
}
