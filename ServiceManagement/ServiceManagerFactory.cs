using System.Runtime.InteropServices;
using ServiceManagement.Linux;
using ServiceManagement.Windows;

namespace ServiceManagement;

public static class ServiceManagerFactory
{
    public static IServiceManager Create(bool userScope)
    {
        if (OperatingSystem.IsWindows())
        {
            if (userScope)
            {
                throw new ServiceManagerException("--user 仅适用于 Linux 上的 systemd 用户实例。");
            }

            return new WindowsServiceManager();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxServiceManager(userScope);
        }

        throw new ServiceManagerException($"当前平台不受支持: {RuntimeInformation.OSDescription}");
    }
}
