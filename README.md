# Dell G 系列控制台 v3.6.19

[![最新版本](https://img.shields.io/github/v/release/skt1-zed/DellG15Console?label=最新版本&color=3B9EFF)](https://github.com/skt1-zed/DellG15Console/releases/latest)
[![发布站点](https://img.shields.io/badge/发布站点-在线-3B9EFF)](https://skt1-zed.github.io/DellG15Console/)

[⬇ **下载最新版本**](https://github.com/skt1-zed/DellG15Console/releases/latest) ｜ [🌐 **在线发布站**](https://skt1-zed.github.io/DellG15Console/)

戴尔 G 系列游戏本（G3 / G5 / G7 / G15 / G16 等）的本地控制台（Windows 桌面应用）。启动自动识别机型，实时显示 CPU / GPU 温度、功耗、
占用率与风扇转速，并通过戴尔官方的 BIOS 属性接口**真实切换**散热策略、显卡输出模式、充电策略、
键盘背光与设备开关。

WPF + .NET 8，单 exe，无安装、无后台服务；平时不联网，只在手动检查更新时访问更新地址。

---

## 一、先看能力边界（重要）

| 能力 | 是否真实生效 | 实现方式 |
| --- | --- | --- |
| 机型自动识别 | 是 | `Win32_ComputerSystem` / `Win32_ComputerSystemProduct` / `Win32_BIOS`，归一化为 `G15 5511` 这类机型名 |
| 内存型号 / 频率 / 容量 | 是 | `Win32_PhysicalMemory`（PartNumber、ConfiguredClockSpeed、Capacity、SMBIOSMemoryType、DeviceLocator） |
| CPU / GPU 温度、功耗、占用、频率 | 是 | LibreHardwareMonitorLib（MSR / NVAPI / EC） |
| 风扇转速 | 是（实测） | 双通道：先读主板/GPU 的 Fan 传感器，没有就转 `root\WMI\AWCCWmiMethodFunction` 的 ACPI-WMI 接口；本机实测 1500~2900 RPM，2 秒刷新 |
| G 模式 / 散热策略 | 是（走 EC 直通） | AWCC 的 `Thermal_Control` 把 EC 直接切到目标曲线，风扇几秒内改转速；只写 BIOS 属性是"存值"，要重启才生效 |
| 显卡输出模式 | 是 | `HybridGraphics`（混合输出 / 独显直连），切换后需重启 |
| 充电策略与自定义区间 | 是 | `PrimaryBattChargeCfg`、`AdvBatteryChargeCfg`、`CustomChargeStart`、`CustomChargeStop` |
| 键盘背光与超时 | 是 | `KeyboardIllumination`、`KbdBacklightTimeoutAc`、`KbdBacklightTimeoutBatt` |
| 设备开关（摄像头 / 麦克风 / 网卡 / 蓝牙 / 扬声器） | 是 | `Camera`、`Microphone`、`WirelessLan`、`BluetoothDevice`、`InternalSpeaker` |

关于"真实控制风扇"，需要说清楚：

**读取**：G15 的转速不走标准传感器（EC 层是空的，LibreHardwareMonitor 在本机一个 Fan 传感器都没有），
戴尔把它做进了 BIOS 的 ACPI-WMI 设备 `ACPI\PNP0C14\AWCC_0`。参数是打包整数：

```
Thermal_Information(arg)
  arg = (传感器号 << 8) | 4    → 传感器温度（℃）
  arg = (风扇号   << 8) | 5    → 风扇转速（RPM）
  arg = (风扇号   << 8) | 6    → 风扇占空比（%）
```

风扇号按机型不同，本机实测是 **50（CPU 侧）/ 51（GPU 侧）**；程序启动时先试 50/51，不中再扫 49~99 全区间，
命中结果缓存，单次调用约 20 ms，因此按 2 秒限频刷新，其余时间复用上次读数。

**写入（v2.6 重做，这是"G 模式不生效"的根因）**：风扇曲线固化在 EC 里，软件能做的是切换 EC 执行哪一套曲线。
两条通道的实测结论：

| 通道 | 现象 |
| --- | --- |
| 写 BIOS 属性 `ThermalManagement` | 返回 `Status=0`，属性值立刻变成 `UltraPerformance`，**风扇转速不动，反而降到 1050 RPM** |
| AWCC `Thermal_Control((mode << 8) | 1)` | 返回 `0`，风扇 1545 → 2342 → 4129 → **4962 RPM**，属性同步变成 `UltraPerformance` |

结论：DCIM 属性写入只是"预置值/影子值"，真正驱动 EC 的是 AWCC 的 ACPI-WMI 方法。旧版本只写属性、又用属性回读验证，
于是界面上"已应用"、机器毫无变化——就是所谓"G 模式不生效"。

本机（G15 5511 / BIOS 1.29.0）实测的编码：**静音 163 / 均衡 160 / 冷却 162 / G 模式 171**；
tcc-g15 文档里的 150/151/152/153 这套旧枚举在本机一律返回 `0xFFFFFFFF`，不能用；164/165 同样不支持。
程序现在走 `Thermal_Control` 直通 EC，切换后 700 ms 重新向固件读一次属性做交叉校验，界面上给出
`已生效（EC 已切换，风扇曲线立即变化） · 固件已同步`；AWCC 接口不可用时自动退回写属性并如实提示"重启后生效"。

如果你要 EC 层的手动 RPM，需要签名内核驱动并按机型逆向寄存器映射，风险高且不通用，本项目不做。

## 一之二、机身 G 键怎么生效（v2.7~v2.9.5）

G15 的机身 G 键由固件/服务转发，不装 AWCC 时按下去系统层面往往什么都没有。程序给了两条互补的路径：

1. **键盘钩子（`Services/GKeyHotkey.cs`）**——`SetWindowsHookEx(WH_KEYBOARD_LL)`，只监听不吞键，
   始终 `CallNextHookEx`，所以那个键原有的功能不受影响。设置页点一次“学习 G 键”，按一下机身 G 键即完成绑定
   （存 `%LOCALAPPDATA%\DellG15Console\gkey.json`，记录 vk + scan + extended）。
   学习完成后每按一次，就在 **G 模式 ↔ 均衡** 之间切换，并直接走 `Thermal_Control` 命令 EC，右下角弹提示。
2. **固件跟随（默认开启，可在设置页关掉）**——每 3 秒直读固件 `ThermalManagement`（单属性查询，不走 93 项缓存）。
   **只有固件值发生了新的跳变、且这个值不是自己刚写的**，并且连读两次（约 6 秒）都停在同一个值上，才把 EC 切过去。
   这条路径是给“机身 G 键只写固件、不产生按键事件”的机型兜底的。

为什么跟随要这么保守：本机这块 BIOS 在 EC 切换后不一定立刻回写属性，单看“属性值和记录不一致”就动手，
会把用户刚点的档位顶回旧值（v2.9 早期版本踩过）。所以现在 `liveApply` 里同步基准值、按“跳变 + 二次确认”判定，
并保留“立即按固件档位同步”的手动兜底按钮。

其它同批修掉的问题：档位连点会丢（现在排队，以最后一次为准）、状态栏提示不消失（6 秒自动清空）、
回读只试一次就判失败（现在 0.7/1.2/2.0 秒三次重试，且不再推翻已生效的选择）。

## 二、实现要点

**属性名来自真机，不靠猜。** 所有属性名都在这台 G15 5511 上以管理员权限只读枚举
`root\dcim\sysman\biosattributes` 得到（本机 93 项可写/可读项），不是照文档抄的。
早期版本用了文档里常见的 `ThermalMode`，但这台机器上它根本不存在——这就是"界面点得动、机器没反应"的典型原因。

**双后端写入。** 首选 `BIOSAttributeInterface.SetAttribute`；失败时回退 `DCIM_BIOSService.SetBIOSAttributes`。
两条路都走不通时明确报错，不会假装成功。

**写完回读（且读的是固件、不是内存里的旧快照）。** 切换散热模式后先等固件同步、再重新 `Refresh()` 一遍属性表比对，界面给出三种状态：
`已应用`（立即生效）/ `已提交，重启后生效`（如 `HybridGraphics`）/ `写入失败`（附原因）。

**能力探测。** 没有的属性直接隐藏对应控件；非管理员启动时只读展示并提示需要管理员权限，
不会出现"按钮在那儿但点了没用"。

**对性能的影响。** 采样在单个后台线程按固定间隔执行，UI 线程只做数据搬运；
默认 1 秒采样，可切 0.5 / 1 / 2 / 5 秒。传感器驱动只加载一次，全程序单进程，无常驻服务。

## 三、界面（6 页）

1. **概览** — CPU 卡、GPU 卡上下排列（温度大数字 + 功耗 / 风扇 / 占用 / 频率 + 90 秒温度曲线），
   散热模式快捷切换、内存条详情、机器摘要条。
2. **性能** — 散热策略四档（静音 / 均衡 / 冷却 / G 模式）、显卡输出模式、可用核心数、Speed Shift。
3. **电池** — 健康度（设计容量 / 满充容量 / 循环次数）、五种充电策略、自定义充电区间滑块。
4. **外设** — 键盘背光档位、交流电 / 电池两种超时、五个设备开关。
5. **系统信息** — 整机 / 处理器 / 图形 / 内存 / 存储 / 系统 六组清单。
6. **设置** — 采样间隔、窗口置顶、已探测到的 BIOS 属性总表、一键复制诊断文本。

## 四、构建

```bat
build.cmd
```

或手动：

```bat
dotnet publish src\DellG15Console\DellG15Console.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

产物：`dist\win-x64\DellG15Console.exe`（约 64 MB，自包含，目标机无需装 .NET）。

## 五、运行

双击 exe。程序会请求管理员权限（读传感器驱动、写 BIOS 属性都需要）。

- 拒绝提权：只读模式，温度和功耗照常显示，写操作全部置灰。
- 品牌驱动：风扇转速依赖 LibreHardwareMonitor 内核驱动，首次运行需放行。

## 六、目录

```
src/DellG15Console/
  Models/            数据模型
  Services/          WMI、机型识别、内存、传感器、BIOS 属性、电池、清单
  ViewModels/        MVVM（SensorHub 采样、BiosControls 写入与回读、各页 VM）
  Views/             6 个页面
  Controls/          Sparkline 曲线控件
  Themes/Theme.xaml  配色与控件样式
tests/SelfTest/     跨平台自检工程
```

## 七、已知限制

- 仅适配戴尔商用/消费机型的 DCIM BIOS 属性接口；非戴尔机器会自动降级为只读展示。
- 风扇转速依赖 `root\WMI\AWCCWmiMethodFunction`：BIOS 没提供该设备、或没提权时显示 `--`，诊断里会写明原因。
- `HybridGraphics`、`SecureBoot` 一类属性切换后必须重启才生效，程序会明确标注。

## 八、真机实测记录（Dell G 系列）

| 项目 | 实测结果 |
| --- | --- |
| 机型识别 | `G15 5511`，BIOS 1.29.0（2024-04-11），主板编号与服务编号已脱敏 |
| 采样耗时 | 冷启动首拍 ~630 ms（NVAPI 初始化），热态稳定 **93~110 ms**（显卡 2 秒刷一次） |
| 进程开销 | 单核 **0.9%**，内存 ~261 MB，17 线程，无网络、无后台服务 |
| CPU | 温度 / 功耗 / 占用率 / 频率（4.05 GHz 实测）全部真实 |
| GPU | 温度 / 功耗 / 占用率 / 核心频率（1740 MHz 实测）全部真实 |
| 内存 | `HMAA1GS6CJR6N-XN` ×2，DDR4-3200，8 GB + 8 GB，双槽 |
| 风扇转速 | **实测 1450~2900 RPM**：EC 层零传感器，改用 AWCC ACPI-WMI 接口（风扇号 50/51）；与独立 WMI 查询同刻比对一致（程序 1540/1724 ↔ 直读 1503/1656） |
| G 模式写入 | 点击后固件 `ThermalManagement` 由 `Optimized` 变为 `UltraPerformance`，已用独立 WMI 查询核验；再点“均衡”可还原 |
