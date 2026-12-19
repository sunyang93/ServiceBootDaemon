# ServiceBootDaemon

`ServiceBootDaemon` 是一个基于 .NET 10 的后台 Worker 服务，用于从 S3 兼容对象存储（RustFS、MinIO 等）自动发现、下载并部署最新版本的业务服务，同时提供 S3 熔断、系统服务巡检、部署失败回滚、部署版本记录，以及 Zenoh 配置查询、进程信息查询和在线状态（Liveliness）能力。

项目可作为普通控制台程序运行，也可注册为 Windows 服务或 Linux systemd 服务。

## 功能概览

- **S3 版本发现与下载**
  - 按 `S3:PollIntervalSeconds` 周期列出 `{S3:Prefix}/` 下的直接对象，使用严格 SemVer 2.0.0 选择最高版本
  - 对象键格式为 `{Prefix}/{Version}.{zip|7z}`，仅支持 `zip` 和 `7z`；同一版本同时存在时优先选择 `zip`
  - 下载到 `Package:Directory`（默认 `Package/Version`），并使用 `.latest-version` 记录已下载版本
  - 支持版本升级、回滚到更低版本；本地记录版本不同或文件缺失/大小不一致时重新下载
  - 若压缩包已下载但尚未成功部署（或解压目录缺失），后续周期会跳过网络下载并重试解压与部署
- **S3 熔断机制**
  - 查询或下载连续失败（含超时）达到 `CircuitBreakerFailureThreshold` 后打开熔断器
  - 熔断期间跳过 S3 请求，冷却结束后进行一次半开探测
  - 探测成功关闭熔断器并清零失败计数，失败则重新打开
  - 解压或服务创建/启动失败不计入 S3 熔断失败次数
- **按版本解压**
  - 解压到 `Service:Directory/<版本号>`，按版本保留独立目录，不覆盖正在运行版本的文件夹
  - 保留压缩包内原始子目录结构，防止压缩包路径穿越（zip-slip）
  - Windows 查找 `.exe`，Linux 查找 ELF/脚本并在需要时补充执行权限
- **系统服务管理**
  - 使用独立的 `ServiceManagement` 类库管理 Windows 服务和 Linux systemd 服务
  - 自动查找解压目录中的可执行文件，并更新 `appsettings.json` 当前平台节点的 `BinaryPath`
  - 服务已存在时先停止并删除，再按配置重新创建，并按 `StartAfterCreate` 启动
  - 删除旧服务、创建新服务或启动失败时自动回滚到上一个版本
- **当前部署版本记录**
  - 服务成功创建并启动后，将版本号写入 `Package:Directory/.deployed-version`
  - 安装失败并回滚时保持旧部署版本记录不变
- **服务状态巡检**
  - `ServiceMonitorWorker` 按 `ServiceMonitor:CheckIntervalSeconds` 周期检查当前平台配置的服务
  - 服务未安装时校验 `BinaryPath` 指向的文件存在后创建并启动；已安装但未运行时自动启动
  - 巡检与版本更新操作通过信号量串行执行，避免相互干扰
- **Zenoh 配置查询、进程信息查询与服务在线状态**
  - `ZenohQueryableWorker` 声明配置查询、进程信息查询和 LivelinessToken 三个资源，复用同一个 Zenoh Session
  - 配置查询每次读取 `appsettings.json` 最新内容并应答
  - 进程信息查询返回当前进程 JSON 信息，兼容 Windows 和 Linux
  - LivelinessToken 在 Session 存活期间表示服务在线，退出或释放时自动撤销
- **日志（Serilog）**
  - 统一输出到控制台和按天滚动的 JSON 日志文件（`logs/log-YYYYMMDD.json`）
  - 默认保留最近 30 个按天日志文件（约 30 天），全部配置位于 `appsettings.json` 的 `Serilog` 节
- **跨平台托管**
  - Windows：使用 `WindowsServiceLifetime`，服务启动时自动将工作目录切换到可执行文件所在目录
  - Linux：使用 `SystemdLifetime`，systemd 下通过 `Type=notify` 上报就绪状态

## 项目结构

```text
ServiceBootDaemon/
├─ ServiceBootDaemon/                      # Worker 主程序
│  ├─ Models/
│  │  └─ ArtifactObject.cs                 # S3 版本对象模型
│  ├─ Options/                             # 配置选项
│  │  ├─ PackageOptions.cs
│  │  ├─ PackageMonitorOptions.cs
│  │  ├─ S3Options.cs
│  │  ├─ ServiceManagementOptions.cs
│  │  ├─ ServiceMonitorOptions.cs
│  │  ├─ ServiceOptions.cs
│  │  └─ ZenohOptions.cs
│  ├─ Services/                            # 业务实现
│  │  ├─ ArchiveExtractor.cs               # 按版本解压与 zip-slip 防护
│  │  ├─ ArtifactKeyParser.cs              # 对象键解析与严格 SemVer 校验
│  │  ├─ S3CircuitBreaker.cs               # S3 熔断器
│  │  ├─ S3ObjectDownloader.cs             # 下载与版本记录
│  │  ├─ S3ObjectLocator.cs                # 最高版本查询
│  │  └─ ServiceInstaller.cs               # 服务创建、更新、回滚与巡检
│  ├─ PackageMonitorWorker.cs              # S3 查询、下载、解压与部署流程
│  ├─ ServiceMonitorWorker.cs              # 目标服务状态巡检
│  ├─ ZenohQueryableWorker.cs              # Zenoh 配置/进程信息查询与 LivelinessToken
│  ├─ Program.cs                           # Host、Options、Serilog 与依赖注入注册
│  ├─ appsettings.json                     # 实际配置文件
│  ├─ Properties/launchSettings.json
│  └─ deploy/                              # Windows/Linux 部署脚本与部署说明
├─ ServiceManagement/                      # Windows/Linux 服务管理类库
│  ├─ Windows/
│  │  ├─ WindowsServiceManager.cs          # Windows SCM 实现
│  │  └─ WindowsAccountHelper.cs           # 授予“作为服务登录”权限
│  ├─ Linux/
│  │  ├─ LinuxServiceManager.cs            # systemd 实现
│  │  ├─ SystemdClient.cs                  # systemd D-Bus 客户端
│  │  └─ SystemdUnitFile.cs                # unit 文件读写
│  ├─ IServiceManager.cs
│  ├─ ServiceManagerFactory.cs
│  └─ ServiceModels.cs
├─ .gitignore
├─ README.md
└─ ServiceBootDaemon.slnx
```

运行时会在程序目录（发布目录或项目目录）下生成以下目录，均已加入 `.gitignore` 不入库：

```text
ServiceBootDaemon/
├─ Package/Version/                        # 默认下载目录
├─ Service/Version/                        # 默认解压目录
└─ logs/                                   # Serilog 日志文件
```

## 配置说明

配置文件位于 `ServiceBootDaemon/appsettings.json`。敏感信息建议通过环境变量覆盖，例如 `S3__AccessKey`、`S3__SecretKey`、`ServiceManagement__Windows__Password`。

- 所有 Options 在启动时绑定并校验，配置非法（如必填项为空、超时/周期小于等于 0、KeyExpression 为空等）会直接启动失败
- 程序启动时同时校验 `ServiceManagement:Windows` 与 `ServiceManagement:Linux` 的 `Name`、`BinaryPath` 非空，即使当前只运行在其中一个平台
- 除 Zenoh 配置查询直接读取文件外，修改 `appsettings.json` 后需要重启服务生效

### 日志（Serilog）

```json
"Serilog": {
  "Using": [
    "Serilog.Sinks.Console",
    "Serilog.Sinks.File"
  ],
  "MinimumLevel": {
    "Default": "Information",
    "Override": {
      "Microsoft": "Warning",
      "Microsoft.Hosting.Lifetime": "Information"
    }
  },
  "WriteTo": [
    {
      "Name": "Console",
      "Args": {
        "outputTemplate": "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"
      }
    },
    {
      "Name": "File",
      "Args": {
        "path": "logs/log-.json",
        "rollingInterval": "Day",
        "retainedFileCountLimit": 30,
        "formatter": "Serilog.Formatting.Compact.CompactJsonFormatter, Serilog.Formatting.Compact"
      }
    }
  ],
  "Enrich": [
    "FromLogContext"
  ]
}
```

- 控制台：按 `outputTemplate` 输出，便于直接在终端查看
- 文件：写入 `logs/log-YYYYMMDD.json`，每行一条紧凑 JSON 日志，便于用 `jq`、日志采集或分析工具处理
- `retainedFileCountLimit`：按天滚动时保留最近 30 个日志文件（约 30 天）
- `MinimumLevel`：默认 `Information`，`Microsoft` 命名空间为 `Warning`；可通过环境变量覆盖，例如 `Serilog__MinimumLevel__Default=Debug`
- 日志文件相对路径基于当前工作目录；作为 Windows 服务运行时程序会自动切换到可执行文件所在目录
- `logs/` 已加入 `.gitignore`
- 修改 `Serilog` 配置后需要重启服务生效

### S3

```json
"S3": {
  "ServiceUrl": "http://127.0.0.1:9000",
  "AccessKey": "",
  "SecretKey": "",
  "Region": "us-east-1",
  "Bucket": "downloads",
  "Prefix": "releases",
  "ForcePathStyle": true,
  "PollIntervalSeconds": 30,
  "QueryTimeoutSeconds": 10,
  "DownloadTimeoutSeconds": 300,
  "CircuitBreakerFailureThreshold": 3,
  "CircuitBreakerOpenSeconds": 60
}
```

- `AccessKey` 与 `SecretKey` 必须同时配置或同时留空
- 使用 `S3:Region` 作为签名区域（`AuthenticationRegion`），配合 `ServiceUrl` 和 `ForcePathStyle` 访问 S3 兼容服务；不要再同时配置 AWS 官方 `RegionEndpoint`，否则可能被覆盖并请求到 AWS 官方 S3
- 列表查询使用 `Delimiter=/`，仅检查 `{Prefix}/` 下的直接对象，嵌套子目录不参与版本选择
- 对象键格式：`{Prefix}/{Version}.{zip|7z}`，版本号必须符合严格 SemVer 2.0.0，例如 `1.0.2`、`2.0.0-rc.1+build.5`
- 单次查询超过 `QueryTimeoutSeconds`、单次下载超过 `DownloadTimeoutSeconds` 会取消并放弃本次操作，等待下个查询周期，不自动重试
- S3 查询或下载连续失败（包含超时）达到 `CircuitBreakerFailureThreshold` 后熔断 `CircuitBreakerOpenSeconds` 秒；冷却结束后进行一次半开探测，成功关闭熔断器，失败重新熔断
- 解压或服务安装失败不计入 S3 熔断失败次数
- 敏感配置建议通过环境变量注入：`S3__AccessKey`、`S3__SecretKey`、`ServiceManagement__Windows__Password` 等

### 下载与解压目录

```json
"Package": {
  "Directory": "Package/Version"
},
"Service": {
  "Directory": "Service/Version"
}
```

相对路径基于应用内容根目录，也可以配置绝对路径。

- `Package:Directory` 默认为 `Package/Version`，`Service:Directory` 默认为 `Service/Version`
- `Package:Directory/.latest-version`：最近一次下载成功的版本号
- `Package:Directory/.deployed-version`：当前已成功部署的服务版本号
- `Service:Directory/<版本号>/...`：对应版本的解压目录
- `Package`、`Service` 目录均已加入 `.gitignore` 不入库

版本记录说明：

- 版本号比较仅判断是否相等，不做 SemVer 大小比较，因此远端回滚到更低版本（版本号不同）也会触发下载
- 本地记录版本相同但压缩包缺失或大小与远端不一致时，会重新下载
- 压缩包下载成功但解压/服务创建失败时，`.latest-version` 已是新版本，但 `.deployed-version` 保持旧版本；下个查询周期会跳过网络下载并重试解压与部署
- 只有服务创建并启动成功后才写入 `.deployed-version`

### 包检查开关

```json
"PackageMonitor": {
  "Enabled": true
}
```

- `Enabled`：是否启用 `PackageMonitorWorker`，默认 `true`
- 设置为 `false` 后不会查询 S3、下载压缩包或部署新版本
- 服务巡检 `ServiceMonitorWorker`、Zenoh 配置/进程查询和 LivelinessToken 不受影响
- 修改后需要重启服务生效

### 服务巡检

```json
"ServiceMonitor": {
  "CheckIntervalSeconds": 15
}
```

`ServiceMonitorWorker` 按该间隔检查当前平台配置的服务：

- 服务不存在：校验 `BinaryPath` 指向的文件存在后创建并启动服务
- 服务存在但未运行：调用启动命令；处于 `StartPending`/`ContinuePending`/`StopPending` 时等待下次巡检
- 服务运行中：不执行操作
- 巡检与版本更新流程通过同一个信号量串行执行，避免相互竞争

### Zenoh 查询与服务在线状态

```json
"Zenoh": {
  "AppSettingKeyExpression": "service/boot/appsetting",
  "ProcessInfoKeyExpression": "service/boot/process",
  "LivelinessKeyExpression": "service/boot/alive",
  "ConfigJson": null
}
```

| 用途 | 配置项 | 默认 key | 类型 | 返回内容 |
| --- | --- | --- | --- | --- |
| 配置查询 | `Zenoh:AppSettingKeyExpression` | `service/boot/appsetting` | Queryable | 当前 `appsettings.json` 原文 |
| 进程信息查询 | `Zenoh:ProcessInfoKeyExpression` | `service/boot/process` | Queryable | 当前进程信息 JSON |
| 服务在线状态 | `Zenoh:LivelinessKeyExpression` | `service/boot/alive` | LivelinessToken | 存活令牌，无查询负载 |

说明：

- `Zenoh:ConfigJson`：可选 Zenoh JSON 配置字符串（例如指定连接端点）；为空时使用 Zenoh 默认配置
- 配置查询每次收到查询时读取内容根目录下 `appsettings.json` 的最新内容并同步应答
- 三个资源共享同一个 Zenoh Session；Session 存活期间 LivelinessToken 保持有效，进程退出或 Session 释放时自动撤销
- Zenoh Session 打开或资源声明失败时每 5 秒重试
- 三个 KeyExpression 均不能为空（启动时校验）
- 可通过环境变量覆盖配置，例如 `Zenoh__ConfigJson`、`Zenoh__ProcessInfoKeyExpression`

进程信息查询返回示例：

```json
{
  "processId": 12345,
  "processName": "ServiceBootDaemon",
  "executablePath": "C:\\Program Files\\ServiceBootDaemon\\ServiceBootDaemon.exe",
  "commandLine": "\"C:\\Program Files\\ServiceBootDaemon\\ServiceBootDaemon.exe\"",
  "machineName": "EDGE-01",
  "userName": "SYSTEM",
  "startTimeUtc": "2026-12-18T08:00:00Z",
  "uptimeSeconds": 3600.5,
  "workingSetBytes": 52428800,
  "privateMemoryBytes": 33554432,
  "threadCount": 12,
  "totalProcessorTimeSeconds": 1.25,
  "operatingSystem": "Microsoft Windows 10.0.26100",
  "osArchitecture": "X64",
  "processArchitecture": "X64",
  "frameworkDescription": ".NET 10.0.0",
  "processorCount": 8,
  "is64BitProcess": true
}
```

- 字段包括：`processId`、`processName`、`executablePath`、`commandLine`、`machineName`、`userName`、`startTimeUtc`、`uptimeSeconds`、`workingSetBytes`、`privateMemoryBytes`、`threadCount`、`totalProcessorTimeSeconds`、`operatingSystem`、`osArchitecture`、`processArchitecture`、`frameworkDescription`、`processorCount`、`is64BitProcess`
- 基于 `System.Diagnostics.Process`、`Environment` 和 `RuntimeInformation` 获取，兼容 Windows 和 Linux；平台不支持或无法读取的指标返回 `null`
- 回调内同步读取并应答，避免 Zenoh `Query` 在回调结束后失效

### 服务管理

```json
"ServiceManagement": {
  "Windows": {
    "Name": "ServiceBootDaemon",
    "BinaryPath": "C:\\Program Files\\ServiceBootDaemon\\ServiceBootDaemon.exe",
    "DisplayName": "ServiceBootDaemon Worker Service",
    "Description": "ServiceBootDaemon background worker service.",
    "StartMode": "Automatic",
    "Dependencies": [],
    "Environment": {},
    "GrantLogonRight": false,
    "StartAfterCreate": true,
    "UserScope": false
  },
  "Linux": {
    "Name": "servicebootdaemon",
    "BinaryPath": "/opt/servicebootdaemon/ServiceBootDaemon",
    "DisplayName": "ServiceBootDaemon Worker Service",
    "Description": "ServiceBootDaemon background worker service.",
    "StartMode": "Automatic",
    "Account": "servicebootdaemon",
    "WorkingDirectory": "/opt/servicebootdaemon",
    "Dependencies": [],
    "Environment": {
      "DOTNET_ENVIRONMENT": "Production"
    },
    "StartAfterCreate": true,
    "UserScope": false
  }
}
```

程序通过 `ServiceManagementOptions.GetForCurrentPlatform()` 选择 `Windows` 或 `Linux` 节点。字段与 `ServiceManagement` 类库中的 `ServiceCreateOptions` 对应：

| 字段 | 说明 |
| --- | --- |
| `Name` | 服务名（启动时校验非空） |
| `BinaryPath` | 服务可执行文件路径；部署新版本后会被自动更新（启动时校验非空） |
| `Arguments` | 传递给可执行文件的启动参数，可为空 |
| `DisplayName` | 服务显示名称 |
| `Description` | 服务描述 |
| `StartMode` | `Automatic`、`AutomaticDelayed`、`Manual`、`Disabled` 等 |
| `Account` | 运行服务的账户。Windows 为空/`LocalSystem` 使用本地系统账户；Linux 对应 systemd `User=` |
| `Password` | Windows 服务账户密码 |
| `WorkingDirectory` | 工作目录（Linux 写入 unit 的 `WorkingDirectory=`；Windows SCM 当前实现未设置工作目录） |
| `Dependencies` | 依赖服务列表；Linux 写入 `After=`/`Requires=` |
| `Environment` | 环境变量字典（Linux 写入 `Environment=`；Windows SCM 当前实现未应用） |
| `GrantLogonRight` | Windows 下是否为 `Account` 授予 `SeServiceLogonRight`（“作为服务登录”权限），需要管理员权限 |
| `StartAfterCreate` | 创建服务后是否立即启动 |
| `UserScope` | 仅 Linux 有效，为 `true` 时操作 systemd 用户实例（Windows 上使用会报错） |

平台说明：

- **Windows**：通过 SCM API 管理服务；创建/删除/启动服务需要管理员权限；服务已存在时先停止并删除再创建；修改启动类型、描述、延迟自动启动、依赖服务等由 SCM 实现
- **Linux**：通过 systemd D-Bus API 管理服务；系统作用域写入 `/etc/systemd/system/<Name>.service`，用户作用域写入 `~/.config/systemd/user/<Name>.service`；创建后执行 `daemon-reload`，`StartMode` 为 `Automatic`/`AutomaticDelayed` 时自动 `enable`；删除软件包管理的单元文件需要 `force`
- 服务可执行文件会在解压目录内查找：Windows 查找 `.exe`，优先匹配 `Name.exe`/`BinaryPath` 中的文件名，否则选择最浅层目录中的第一个可执行文件；Linux 接受具有执行权限、ELF 头或 `#!` 脚本头的文件，并补充执行权限

服务更新流程：

1. 解压新版本到 `Service:Directory/<版本号>`
2. 查找可执行文件并更新 `appsettings.json` 当前平台节点的 `BinaryPath`
3. 若服务已存在则停止并删除，再按配置创建新服务，必要时启动
4. 以上任一步骤失败时回滚：
   - 恢复 `appsettings.json` 和内存配置中的旧 `BinaryPath`
   - 使用旧版本可执行文件重新创建并启动服务
   - `.deployed-version` 保持旧版本不变
   - 若找不到旧版本可执行文件或回滚本身也失败，会记录错误日志
5. 部署成功后写入 `.deployed-version`

## 构建与运行

需要 .NET 10 SDK。

```powershell
dotnet restore ServiceBootDaemon.slnx
dotnet build ServiceBootDaemon.slnx -c Release
dotnet run --project ServiceBootDaemon
```

- `dotnet run` 时 `Properties/launchSettings.json` 会设置 `DOTNET_ENVIRONMENT=Development`；如存在对应环境的 `appsettings.{Environment}.json` 会被自动加载
- 本地开发可使用 Docker 启动 RustFS，并在 `appsettings.json` 或环境变量中配置对应凭据、Bucket 和 Prefix
- 运行日志默认写入当前工作目录下的 `logs/`，下载与解压目录写入 `Package/Version` 与 `Service/Version`

## 部署为系统服务

完整发布与安装步骤见 [`ServiceBootDaemon/deploy/README.md`](ServiceBootDaemon/deploy/README.md)。

Windows 和 Linux 均提供了发布、安装、卸载脚本以及对应的服务配置说明；日志统一由 Serilog 写入程序目录（或 systemd 工作目录）下的 `logs/` 文件夹。
