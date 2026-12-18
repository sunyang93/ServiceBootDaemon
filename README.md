# ServiceBootDaemon

`ServiceBootDaemon` 是一个基于 .NET 10 的后台 Worker 服务，用于从 S3 兼容对象存储（RustFS、MinIO 等）自动发现、下载并部署最新版本的业务服务，同时提供 S3 熔断、系统服务巡检、部署失败回滚、部署版本记录，以及 Zenoh 配置查询、进程信息查询和在线状态（Liveliness）能力。

项目可作为普通控制台程序运行，也可注册为 Windows 服务或 Linux systemd 服务。

## 功能概览

- **S3 版本发现与下载**
  - 按配置周期查询 S3，使用严格 SemVer 2.0.0 选择最高版本
  - 支持 `zip` 和 `7z` 压缩包，同一版本同时存在时优先 `zip`
  - 下载到 `Package:Directory`，并使用 `.latest-version` 记录已下载版本
  - 支持版本升级、回滚到更低版本，以及文件缺失/大小不一致时重新下载
- **S3 熔断机制**
  - 查询或下载连续失败（含超时）达到阈值后打开熔断器
  - 熔断期间跳过 S3 请求，冷却结束后进行半开探测
  - 探测成功关闭熔断器，失败则重新打开
- **按版本解压**
  - 解压到 `Service:Directory/<版本号>`，保留旧版本目录和压缩包内原始子目录结构
  - 防止压缩包路径穿越（zip-slip）
  - Windows 查找 `.exe`，Linux 查找 ELF/脚本并补充执行权限
- **系统服务管理**
  - 使用独立的 `ServiceManagement` 类库管理 Windows 服务和 Linux systemd 服务
  - 自动更新当前平台配置节点的 `BinaryPath`
  - 服务已存在时先删除再重新创建，并按 `StartAfterCreate` 启动
  - 删除旧服务、创建新服务或启动失败时自动回滚到上一个版本
- **当前部署版本记录**
  - 服务成功创建并启动后，将版本号写入 `Package:Directory/.deployed-version`
  - 安装失败并回滚时保持旧部署版本记录不变
- **服务状态巡检**
  - `ServiceMonitorWorker` 定时通过 `ServiceManager` 检查服务状态
  - 服务未安装时按当前配置创建并启动；已安装但未运行时自动启动
- **Zenoh 配置查询、进程信息查询与服务在线状态**
  - `ZenohQueryableWorker` 声明 key 为 `service/boot/config`（可在 `Zenoh:KeyExpression` 配置）的 Queryable，每次查询返回当前 `appsettings.json` 的最新内容
  - 声明 key 为 `service/boot/process`（可在 `Zenoh:ProcessInfoKeyExpression` 配置）的 Queryable，返回当前进程 JSON 信息，兼容 Windows 和 Linux
  - 在同一 Session 上声明 `Zenoh:LivelinessKeyExpression`（默认 `service/boot/alive`）的 LivelinessToken，Session 存活期间表示服务在线，退出或释放时自动撤销
- **跨平台托管**
  - Windows：`WindowsServiceLifetime`，日志写入 Windows 事件日志
  - Linux：`SystemdLifetime`，日志写入 systemd journal
  - 直接运行时输出到控制台

## 项目结构

```text
ServiceBootDaemon/
├─ ServiceBootDaemon/              # Worker 主程序
│  ├─ PackageMonitorWorker.cs      # S3 查询、下载、解压与部署流程
│  ├─ ServiceMonitorWorker.cs      # 目标服务状态巡检
│  ├─ ZenohQueryableWorker.cs      # Zenoh 配置/进程信息查询与 LivelinessToken
│  ├─ Options/                     # 配置选项
│  ├─ Services/                    # S3、解压、服务安装、熔断器等实现
│  ├─ Package/                     # 默认下载目录
│  ├─ Service/                     # 默认解压目录（按版本分子目录）
│  ├─ appsettings.json
│  └─ deploy/                      # 部署脚本与部署说明
├─ ServiceManagement/              # Windows/Linux 服务管理类库
└─ ServiceBootDaemon.slnx
```

## 配置说明

配置文件位于 `ServiceBootDaemon/appsettings.json`。敏感信息建议通过环境变量覆盖，例如 `S3__AccessKey`、`S3__SecretKey`、`ServiceManagement__Windows__Password`。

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
- 对象键格式：`{Prefix}/{Version}.{zip|7z}`
- 版本号必须符合严格 SemVer 2.0.0，例如 `1.0.2`、`2.0.0-rc.1+build.5`
- 单次查询/下载超时会放弃本次操作，等待下个查询周期，不自动重试
- S3 查询或下载连续失败（包含超时）达到 `CircuitBreakerFailureThreshold` 后熔断 `CircuitBreakerOpenSeconds` 秒；冷却结束后进行一次半开探测，成功关闭熔断器，失败重新熔断
- 解压或服务安装失败不计入 S3 熔断失败次数
- 敏感配置建议通过环境变量注入：`S3__AccessKey`、`S3__SecretKey`、`ServiceManagement__Windows__Password` 等

### 下载与解压目录

```json
"Package": {
  "Directory": "Package"
},
"Service": {
  "Directory": "Service"
}
```

相对路径基于应用内容根目录（项目目录或发布目录），也可以配置绝对路径。

- `Package/.latest-version`：已下载版本号
- `Package/.deployed-version`：当前已成功部署的服务版本号
- `Service/<版本号>/...`：对应版本的解压目录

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

服务更新与巡检操作通过信号量串行执行，避免相互竞争。

### Zenoh 查询与服务在线状态

```json
"Zenoh": {
  "KeyExpression": "service/boot/config",
  "ProcessInfoKeyExpression": "service/boot/process",
  "LivelinessKeyExpression": "service/boot/alive",
  "ConfigJson": null
}
```

| 用途 | 配置项 | 默认 key | 类型 | 返回内容 |
| --- | --- | --- | --- | --- |
| 配置查询 | `Zenoh:KeyExpression` | `service/boot/config` | Queryable | 当前 `appsettings.json` 原文 |
| 进程信息查询 | `Zenoh:ProcessInfoKeyExpression` | `service/boot/process` | Queryable | 当前进程信息 JSON |
| 服务在线状态 | `Zenoh:LivelinessKeyExpression` | `service/boot/alive` | LivelinessToken | 存活令牌，无查询负载 |

说明：

- `Zenoh:ConfigJson`：可选 Zenoh JSON 配置字符串（例如指定连接端点）；为空时使用 Zenoh 默认配置
- 配置查询每次收到查询时读取 `appsettings.json` 最新内容并同步应答
- 三个资源共享同一个 Zenoh Session；Session 存活期间 LivelinessToken 保持有效，进程退出或 Session 释放时自动撤销
- Zenoh Session 打开或运行失败时每 5 秒重试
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

程序通过 `ServiceManagementOptions.GetForCurrentPlatform()` 选择 `Windows` 或 `Linux` 节点。其他字段与 `ServiceManagement` 类库中的 `ServiceCreateOptions` 对应。

服务更新流程：

1. 解压新版本到 `Service/<版本号>`
2. 查找可执行文件并更新 `appsettings.json` 当前平台节点的 `BinaryPath`
3. 若服务已存在则停止并删除，再按配置创建新服务，必要时启动
4. 以上任一步骤失败时回滚：
   - 恢复 `appsettings.json` 和内存配置中的旧 `BinaryPath`
   - 使用旧版本可执行文件重新创建并启动服务
   - `.deployed-version` 保持旧版本不变
5. 部署成功后写入 `.deployed-version`

## 构建与运行

```powershell
dotnet restore ServiceBootDaemon.slnx
dotnet build ServiceBootDaemon.slnx -c Release
dotnet run --project ServiceBootDaemon
```

本地开发可使用 Docker 启动 RustFS，并在 `appsettings.Development.json` 中配置对应凭据、Bucket 和 Prefix。

## 部署为系统服务

完整发布与安装步骤见 [`ServiceBootDaemon/deploy/README.md`](ServiceBootDaemon/deploy/README.md)。

Windows 和 Linux 均提供了发布、安装、卸载脚本以及对应的服务配置说明。
