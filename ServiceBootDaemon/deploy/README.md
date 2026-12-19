# ServiceBootDaemon 作为系统服务部署

项目已同时接入 Windows 服务（`Microsoft.Extensions.Hosting.WindowsServices`）和
Linux systemd（`Microsoft.Extensions.Hosting.Systemd`）：

- Windows 服务运行时自动使用 `WindowsServiceLifetime`，程序会将工作目录切换到可执行文件目录。
- systemd 运行时自动使用 `SystemdLifetime` 并通过 `Type=notify` 上报就绪状态，unit 中已设置 `WorkingDirectory`。
- 日志统一由 Serilog 写入控制台和 `logs/log-YYYYMMDD.json`（按天滚动、JSON 格式、默认保留 30 天），
  具体配置位于 `appsettings.json` 的 `Serilog` 节。
- 直接 `dotnet run` 时仍以普通控制台进程运行。

## S3 配置

支持任意 S3 协议兼容服务（如 RustFS、MinIO 等）。在 `appsettings.json` 的 `S3`
节点中配置（敏感信息建议通过环境变量 `S3__AccessKey`、`S3__SecretKey` 注入）。
注意不要同时配置官方 RegionEndpoint，项目已固定将 `S3:Region` 作为签名区域
（AuthenticationRegion）并连接到 `S3:ServiceUrl`，避免请求被发往 AWS 官方 S3。
本地 Docker 启动的 RustFS 默认凭据为 `rustfsadmin` / `rustfsadmin`，可在 `appsettings.json`
中修改本地配置，或通过环境变量注入，也可以按环境创建 `appsettings.Development.json`
（Host 会自动加载 `appsettings.{DOTNET_ENVIRONMENT}.json`）。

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
},
"Package": {
  "Directory": "Package/Version"
},
"Service": {
  "Directory": "Service/Version"
},
"PackageMonitor": {
  "Enabled": true
},
"ServiceMonitor": {
  "CheckIntervalSeconds": 15
},
"Zenoh": {
  "AppSettingKeyExpression": "service/boot/appsetting",
  "ProcessInfoKeyExpression": "service/boot/process",
  "LivelinessKeyExpression": "service/boot/alive",
  "ConfigJson": null
},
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

`ServiceManagement` 配置按操作系统区分，程序通过
`ServiceManagementOptions.GetForCurrentPlatform()` 选择 `Windows` 或 `Linux` 节点，
字段与 `ServiceManagement` 类库中的 `ServiceCreateOptions` 对应。程序启动时会校验
`Windows` 和 `Linux` 两个节点的 `Name`、`BinaryPath` 均非空。Windows 的
`Password` 等敏感信息建议通过环境变量（如 `ServiceManagement__Windows__Password`）注入。
Windows SCM 实现当前不会应用 `WorkingDirectory` 和 `Environment` 字段，也不支持
`UserScope=true`；Linux 对应写入 systemd unit 的 `WorkingDirectory=`、`Environment=`、`User=`；
详见根目录 [`README.md`](../../README.md) 的“服务管理”章节。

`PackageMonitorWorker` 受 `PackageMonitor:Enabled` 控制，默认启用；设置为 `false` 后不会查询
S3、下载或部署新版本，但服务巡检和 Zenoh 查询仍会继续运行，修改后需重启服务生效。
启用时，它按 `PollIntervalSeconds`（默认 30 秒）周期列出 `{Prefix}/` 下的直接对象，
按 `{Prefix}/{版本}.{zip|7z}` 命名规则中的语义化版本取最高版本的一个对象；
同一版本同时存在 zip 和 7z 时优先 zip。对象键中的版本号必须符合严格 SemVer 2.0.0。
查询到的对象会下载到 `Package:Directory` 指定的本地目录（默认程序/发布目录下的
`Package/Version`）。下载成功后会在该目录写入 `.latest-version` 文件记录当前已下载版本号；
后续查询判断记录的版本号是否相同以及本地文件是否存在且大小一致（不比较版本号大小），
因此升级或回滚到更低版本（版本号不同），以及对应文件缺失/大小不一致时，都会重新下载并更新记录。
若压缩包已下载但尚未成功部署（例如之前解压或创建服务失败，或解压目录缺失），后续周期会跳过
网络下载并重试解压与部署。

下载后的 zip/7z 压缩包会使用 SharpCompress 解压到 `Service:Directory/<版本号>`
指定的目录（默认 `Service/Version/<版本号>`，例如 `Service/Version/1.0.2`），按版本保留旧目录，
不覆盖正在运行版本的文件夹，并保留压缩包内的原始子目录结构。解压完成后会自动查找
压缩包内的可执行文件（Windows 为 `.exe`，Linux 为 ELF/脚本并在需要时补充执行权限），
将完整路径写回 `appsettings.json` 当前系统对应节点的 `ServiceManagement:Windows|Linux:BinaryPath`，
然后通过 `ServiceManager` 按该节点配置创建当前系统服务（若服务已存在会先停止并删除，再重新创建）。
如果删除旧服务、创建新服务或启动新服务失败，会自动回滚到更新前的版本：恢复
`appsettings.json` 与内存配置中的旧 `BinaryPath`，并删除/重建、启动旧版本服务；
若找不到旧版本可执行文件或回滚本身也失败，会记录错误日志。
`Package:Directory` 下的 `.deployed-version` 文件记录当前已成功部署的服务版本号：
只有服务创建并启动成功后才会把新版本号写入该文件，安装失败并回滚时保持旧记录不变。
同时 `ServiceMonitorWorker` 会按 `ServiceMonitor:CheckIntervalSeconds`（默认 15 秒）周期巡检，
通过 `ServiceManager` 检查当前平台配置的服务状态：服务未安装时校验 `BinaryPath` 对应文件存在后
创建并启动，已安装但不是运行状态时自动启动，服务运行正常时不执行操作。巡检与版本更新操作会串行执行，
避免同时删除/创建/启动服务产生竞争。

`ZenohQueryableWorker` 使用 `ZenohDotNet.Client` 打开 Zenoh Session，并声明以下资源：

- key 为 `Zenoh:AppSettingKeyExpression`（默认 `service/boot/appsetting`）的 Queryable；每次收到查询时读取
  内容根目录（程序目录）下 `appsettings.json` 的最新内容并应答。
- key 为 `Zenoh:ProcessInfoKeyExpression`（默认 `service/boot/process`）的 Queryable；返回当前
  进程信息 JSON（进程 ID、名称、可执行文件路径、命令行、启动时间、运行时长、内存占用、线程数、
  CPU 时间、操作系统/架构、运行时版本等），使用 `System.Diagnostics.Process`、`Environment`
  和 `RuntimeInformation` 实现，兼容 Windows 与 Linux，平台不支持的指标返回 `null`。
- key 为 `Zenoh:LivelinessKeyExpression`（默认 `service/boot/alive`）的 LivelinessToken，
  Session 存活期间表示服务在线，进程退出或 Session 释放时自动撤销。

三个资源共享同一个 Zenoh Session；上述 Zenoh 配置项也都可以通过环境变量覆盖（例如
`Zenoh__AppSettingKeyExpression`、`Zenoh__ProcessInfoKeyExpression`、`Zenoh__LivelinessKeyExpression`）。
`Zenoh:ConfigJson` 可填写 Zenoh 的 JSON 配置字符串（例如指定连接端点），为空时使用 Zenoh
默认配置；Session 打开或资源声明失败时每 5 秒重试。
单次查询超过 `QueryTimeoutSeconds`（默认 10 秒）、单次下载超过
`DownloadTimeoutSeconds`（默认 300 秒）会被取消并放弃本次操作，不自动重试，等待下一个查询周期。
S3 查询或下载连续失败（包含超时）达到 `CircuitBreakerFailureThreshold`（默认 3 次）后，
`S3CircuitBreaker` 会打开熔断器并跳过后续查询 `CircuitBreakerOpenSeconds`（默认 60 秒）；
冷却结束后允许一次半开探测，成功则关闭熔断器并清零失败计数，失败则重新打开。解压或创建服务
失败不计入 S3 熔断失败次数。

`Package/`、`Service/` 目录以及日志目录 `logs/` 已加入 `.gitignore`，运行时生成的数据不会进入源码管理。

## Windows

```powershell
# 1. 发布（自包含单文件）
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\win-x64

# 2. 以管理员身份安装并启动服务（默认服务名 ServiceBootDaemon，开机自启）
.\deploy\windows\install-service.ps1 -ExePath .\publish\win-x64\ServiceBootDaemon.exe

# 查看状态 / 日志（日志文件位于程序目录下的 logs 文件夹）
Get-Service ServiceBootDaemon
Get-Content .\logs\log-*.json -Tail 20

# 卸载
.\deploy\windows\uninstall-service.ps1
```

## Linux

```bash
# 1. 在开发机发布 Linux 版本
dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ./publish/linux-x64

# 2. 将 publish/linux-x64 和 deploy/linux 上传到目标机器后，在目标机器上安装
chmod +x deploy/linux/install.sh deploy/linux/uninstall.sh
sudo ./deploy/linux/install.sh ./publish/linux-x64

# 查看状态 / 日志（日志文件位于 WorkingDirectory/logs 下）
systemctl status servicebootdaemon
tail -f /opt/servicebootdaemon/logs/log-*.json

# 卸载
sudo ./deploy/linux/uninstall.sh
```

默认安装路径为 `/opt/servicebootdaemon`，服务名 `servicebootdaemon`，以系统用户
`servicebootdaemon` 运行并开机自启。`install.sh` 会将安装目录及 `logs` 目录所有者设置为
`servicebootdaemon`，以便守护进程写入 `appsettings.json`、日志和按版本部署目录。
