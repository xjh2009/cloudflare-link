# Cloudflare 联机（PCL Nex 插件）

一个让 PCL Nex 用户通过 Cloudflare TryCloudflare 临时 TCP 隧道进行 Minecraft Java 版联机的插件。房主创建联机后获得一个短联机码，加入者输入联机码即可自动建立跨网隧道，无需公网 IP、路由器端口映射或第三方联机平台。

## 功能特性

- 自动检测 Java/Javaw 进程中已开放的 Minecraft 世界端口，也支持手动填写。
- 自动下载并管理 `cloudflared`，对下载文件执行固定 SHA-256 校验，已有哈希一致的版本时直接复用。
- 使用 cloudflared 本地 metrics API（`/quicktunnel`、`/ready`）获取联机地址与连接状态，不依赖运行日志文本格式。
- 房主创建 TryCloudflare TCP quick tunnel，只展示主机名前缀作为短联机码。
- 加入者创建本地 TCP 入口，并广播到 Minecraft 局域网服务器列表，也可直接连接页面显示的 `127.0.0.1:端口`。
- 加入端通过稳定的 TryCloudflare 边缘入口连接，避免随机子域名 DNS 传播延迟导致刚创建时无法解析。
- 自动验证加入端能否读取房主 Minecraft 状态。
- 插件的 cloudflared 输出统一写入 PCL Nex 软件日志，支持复制联机码、复制本地地址、手动断开和启动器退出清理。
- Windows Job Object 兜底清理子进程，降低启动器异常退出后的残留概率。

## 手动安装

1. 在 GitHub Releases 页面下载最新版本的 `.pclx`。
2. 打开 PCL Nex 的「设置 -> 插件」，安装该 `.pclx` 文件。
3. 重启 PCL Nex 后插件生效。

## 使用

1. 房主在 Minecraft 中「对局域网开放」。
2. 打开「百宝箱 -> Cloudflare 中转」，检测或填写 Minecraft 端口并创建联机，插件会显示一个短联机码。
3. 把短联机码发给其他玩家。
4. 加入者输入短联机码，插件会自动配置本地入口；随后从 Minecraft 的局域网列表进入，或直接连接页面显示的 `127.0.0.1:端口`。

## 注意事项

- 只转发 TCP，适用于 Minecraft Java 版；不支持依赖 UDP 的基岩版联机。
- TryCloudflare 是临时实验服务，没有 SLA 或可用性保证，地址会在房主断开后失效。
- 所有跨网数据都会经过 Cloudflare 网络，延迟取决于双方网络与 Cloudflare 边缘节点。
- Cloudflare 可能调整 quick tunnel 的服务规则；使用时应遵守其在线服务条款。
- 官方 Windows cloudflared 当前提供 AMD64 构建；Windows ARM64 会依赖系统的 x64 模拟层运行。

## 从源码构建

需要 Windows、.NET SDK 以及与仓库相邻的 `PCL2-Nex` 源码：

```powershell
.\scripts\pack.ps1 -Version 1.0.0 -PclHostRoot "..\PCL2-Nex"
```

产物输出到 `artifacts/xjh2009.cloudflare.link-<版本>-anycpu.pclx`。仓库已配置 GitHub Actions：推送 `v*` 标签即可自动构建、测试并发布 Release。

## 许可证

本项目自身代码使用 [Mozilla Public License 2.0](LICENSE)。`cloudflared` 属于 Cloudflare 及其相应权利人，会在首次联机时从官方 GitHub Release 下载到 PCL 插件数据目录。
