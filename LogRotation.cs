namespace WinRecall;

internal static class LogRotation
{
    internal static void Rotate(string path) => File.Move(path, path + ".1", overwrite: true);
}
