using ServiceManagement;

namespace ServiceBootDaemon.Options
{
    /// <summary>
    /// 按操作系统区分的服务管理配置，对应 ServiceManager 项目的 ServiceCreateOptions。
    /// </summary>
    public sealed class ServiceManagementOptions
    {
        public const string SectionName = "ServiceManagement";

        public PlatformServiceOptions Windows { get; set; } = new();

        public PlatformServiceOptions Linux { get; set; } = new();

        public PlatformServiceOptions GetForCurrentPlatform()
        {
            if (OperatingSystem.IsWindows())
            {
                return Windows;
            }

            if (OperatingSystem.IsLinux())
            {
                return Linux;
            }

            throw new PlatformNotSupportedException("当前平台不受 ServiceManager 支持。");
        }
    }

    public sealed class PlatformServiceOptions
    {
        public string Name { get; set; } = string.Empty;

        public string BinaryPath { get; set; } = string.Empty;

        public string? Arguments { get; set; }

        public string? DisplayName { get; set; }

        public string? Description { get; set; }

        public ServiceStartMode StartMode { get; set; } = ServiceStartMode.Automatic;

        public string? Account { get; set; }

        public string? Password { get; set; }

        public string? WorkingDirectory { get; set; }

        public string[] Dependencies { get; set; } = [];

        public Dictionary<string, string> Environment { get; set; } = new();

        public bool GrantLogonRight { get; set; }

        public bool StartAfterCreate { get; set; }

        public bool UserScope { get; set; }

        public ServiceCreateOptions ToCreateOptions()
        {
            return new ServiceCreateOptions
            {
                Name = Name,
                BinaryPath = BinaryPath,
                Arguments = Arguments,
                DisplayName = DisplayName,
                Description = Description,
                StartMode = StartMode,
                Account = Account,
                Password = Password,
                WorkingDirectory = WorkingDirectory,
                Dependencies = Dependencies,
                Environment = Environment,
                GrantLogonRight = GrantLogonRight,
                StartAfterCreate = StartAfterCreate,
                UserScope = UserScope,
            };
        }
    }
}
