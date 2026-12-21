using System.Runtime.InteropServices;

namespace WinRecall;

/// <summary>
/// 通过 Toolhelp 进程快照解析父进程（每次现取，窗口事件频率低）。
/// 注意：PROCESSENTRY32.dwSize 必须先赋值，否则 Process32First 会失败（ERROR_BAD_LENGTH）。
/// </summary>
public static class ParentResolver
{
    public static bool TryGetParentInfo(uint processId, out uint parentProcessId, out string parentExeName)
    {
        parentProcessId = 0;
        parentExeName = string.Empty;

        if (processId == 0)
        {
            return false;
        }

        IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            AppLog.Warn($"创建进程快照失败，错误码={Marshal.GetLastWin32Error()}");
            return false;
        }

        try
        {
            var entry = new NativeMethods.PROCESSENTRY32
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32>(),
                szExeFile = string.Empty
            };

            if (!NativeMethods.Process32First(snapshot, ref entry))
            {
                AppLog.Warn($"Process32First 失败，错误码={Marshal.GetLastWin32Error()}");
                return false;
            }

            var namesByPid = new Dictionary<uint, string>();
            uint? foundParent = null;

            do
            {
                namesByPid[entry.th32ProcessID] = Path.GetFileNameWithoutExtension(entry.szExeFile ?? string.Empty);
                if (entry.th32ProcessID == processId)
                {
                    foundParent = entry.th32ParentProcessID;
                }

                entry.dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32>();
            }
            while (NativeMethods.Process32Next(snapshot, ref entry));

            if (foundParent is null || foundParent.Value == 0)
            {
                return false;
            }

            parentProcessId = foundParent.Value;

            if (!namesByPid.TryGetValue(parentProcessId, out string? parentName) || string.IsNullOrEmpty(parentName))
            {
                // 父进程已退出。
                parentProcessId = 0;
                return false;
            }

            parentExeName = parentName;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"解析父进程失败: {ex.Message}");
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }
    }
}
