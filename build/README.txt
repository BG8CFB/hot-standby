══════════════════════════════════════════════════
  HotHA 双机热备 快速指南
  （版本：见管理控制台状态栏、「更多 → 关于 HotHA」或安装包文件名）
══════════════════════════════════════════════════

【组成】
  HotHA.Gui.exe  管理控制台（概览 / 同步任务 / 事件 / 设置四页，另有配置向导）
  Ha.Agent.exe   后台服务（心跳/虚拟IP/同步引擎，随系统自启）
  hotha.exe      命令行工具（在安装目录里执行，用法见下方【常用命令】；
                 开始菜单的「HotHA 命令提示符」会直接在安装目录打开命令行，敲 hotha 即可用）
  注：开机自启任务对「安装时登录的账户」生效；换账户登录后请在控制台「设置」页的「控制台」
  分组里重新勾选「开机自动启动控制台」（任务由登录用户自建即绑定到正确账户）。

【两台服务器都安装本软件后，按下面的顺序各配置一次：】
  1. 先配置第一台（主节点）：桌面双击「HotHA 双机热备」打开控制台，首次运行自动进入配置向导。
     角色选「本机做主节点」，依次走 7 步：角色 → 环境检查 → 心跳网络 → 虚拟 IP → 同步任务
     → 切换设置 → 确认并启动。心跳地址与见证地址会自动探测，通常直接「下一步」；
     虚拟 IP 填业务统一访问地址（如 192.168.1.3）；同步任务按需添加 MySQL / SQL Server /
     PostgreSQL / 文件目录。
  2. 第一台完成后，结果页会显示一个一次性配对码（8 位，30 分钟内有效，只能用一次，输错 5 次作废）。
     把配对码和第一台的 IP 记下来。
  3. 再配置第二台：向导里角色选「加入现有集群」，填第一台的 IP 和配对码，依次走 4 步：
     角色 → 环境检查 → 连接主节点 → 确认并加入。心跳、虚拟 IP、同步任务会自动与第一台对齐。
  4. 两台控制台都显示「保护中」后，业务改用虚拟 IP 访问。
  对端网络暂时不通时改用离线方式：第一台在安装目录里执行 hotha pair export 导出配置文件，
  安全地拷到第二台，在第二台执行 hotha pair import <文件>。

【常用命令】（命令行工具是安装目录里的 hotha.exe，默认在 C:\Program Files\HotHA；
  先在命令提示符里 cd 到安装目录再执行，或从开始菜单「HotHA 命令提示符」进入）
  hotha status    查看当前主备状态
  hotha failover  手动主备倒换（计划维护用；--force 跳过回切偏差校验强切）
  hotha takeover  强制本机升主（仅对端确认已停机时使用，两段确认）
  hotha elect-source  选择本机为数据权威端（脑裂分叉后的裁决：对端须离线，对端数据将被覆盖）
  hotha pause     暂停全部同步任务（引擎继续运行，恢复后自动补同步）
  hotha resume    恢复已暂停的同步任务
  hotha pair export [路径]  导出对端配置文件（含配对 Token，拷到对端导入即配对）
  hotha pair import <文件>  导入对端导出的配置（自动采纳 Token，随后 stop/start 生效）
  hotha diag      一键诊断包（配置/日志/网络状态打包，排障附件）
  hotha selftest  本机环境自检
  hotha tls12 report   检查本机 TLS 1.2 与 .NET 强加密开关状态
  hotha tls12 enable   启用 TLS 1.2 与 .NET 强加密（Server 2008 R2 / Win7 建议执行一次后重启）

【运行环境】
  64 位 Windows 7 SP1 / Server 2008 R2 SP1 ~ Windows 11 / Server 2025。
  不支持：Windows 8（非 8.1）、Windows 10 1507/1511、Server 2008（非 R2）、全部 32 位
  （这些系统装不上 .NET Framework 4.8）。安装包已内嵌 .NET Framework 4.8 离线安装器：
  缺运行时的机器会在安装过程中自动静默安装（需要重启时会提示，重启后重跑安装包即可）。
  Win7 / Server 2008 R2 默认未启用 TLS 1.2（数据库加密连接与启用 SSL 的 SMTP 告警邮件需要它）：安装时
  可在「附加任务」勾选自动启用，或装好后执行一次 hotha tls12 enable（改的是全机注册表，hotha tls12 disable
  可撤销）。

【日志位置】
  %ProgramData%\HotHA\logs\  与  控制台的「事件」页

【老系统提示（Server 2008 R2 / Win7）】
  建议先打 SHA-2 更新（KB4474419）与 TLS 1.2 更新（KB4019276）：未打 KB4474419 时
  内嵌的 .NET 4.8 安装器可能因签名链验证失败（退出码 1603）。装好本软件后执行一次
  hotha tls12 enable。

【无人值守安装（运维参考）】
  推荐命令行（管理员）：
    HotHA-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /DIR="C:\Program Files\HotHA"
  · /SUPPRESSMSGBOXES 必带：/VERYSILENT 仍会显示安装/卸载期错误框（如文件被占用），不带会挂起等待点击
  · /NORESTART 必带：需要重启时（如刚装完内嵌 .NET 4.8），不带 /NORESTART 的 /VERYSILENT 会直接重启机器
  · 开机自启控制台与启用 TLS 1.2 两项任务默认不勾，桌面快捷方式任务默认勾选：要开机自启控制台加
    /MERGETASKS="guiautostart"；Win7/2008R2 要自动开 TLS 1.2 加 /MERGETASKS="tls12"（可逗号并列）。
  · /TASKS= 与 /MERGETASKS= 的区别：前者只选中列出的任务、其余一律取消（例如带 /TASKS="guiautostart"
    就不再创建桌面快捷方式）；后者在默认勾选之外追加或撤销列出的任务
  · 常见退出码：0 成功；1 初始化失败（系统不支持/降级防护等预检不过）；5 安装中取消/中止；
    7 准备阶段失败（.NET 4.8 装不上等）；8 需要重启后重跑（典型：刚静默装完 .NET 4.8）
  · 退出码 0 不代表服务已就位（服务安装失败时安装退出码仍为 0），部署脚本应以
    sc query HotHA 显示 Running 为最终验收
  · 卸载：unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART（集群数据默认保留；卸载器在静默
    模式下不询问删除数据，要删数据须装前/卸后手动执行 hotha purge-data）

【许可证】开源软件，按 GPL-3.0 协议提供：许可证全文见安装目录下的 LICENSE.txt，随包第三方组件
  的版权与许可声明见 THIRD-PARTY-NOTICES.txt，源码：https://github.com/BG8CFB/hot-standby

【技术支持】问题与建议：https://github.com/BG8CFB/hot-standby/issues
