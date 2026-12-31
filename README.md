# GConsole v3.7.7

[![最新版本](https://img.shields.io/github/v/release/skt1-zed/DellG15Console?label=最新版本&color=3B9EFF)](https://github.com/skt1-zed/DellG15Console/releases/latest)
[![发布站点](https://img.shields.io/badge/发布站点-在线-3B9EFF)](https://skt1-zed.github.io/DellG15Console/)

[⬇ **下载最新版本**](https://github.com/skt1-zed/DellG15Console/releases/latest) ｜ [🌐 **在线发布站**](https://skt1-zed.github.io/DellG15Console/)

面向戴尔 G 系列游戏本的轻量本地控制台：实时监控温度 / 功耗 / 占用，切换散热、显卡、充电策略、键盘背光与设备开关，内置录屏一键出片。WPF + .NET 10 便携整包，离线运行，不装后台服务。

## 核心特性

- ⚡ **极速轻量**：原生 WPF + .NET 10 散文件便携整包，解压即用；空载约 0.2% CPU、内存约 185 MB，单进程无常驻子代理；探测与枚举后台并行、分页按需装配，第二次起冷启动约 1.4 秒；窗口最小化 / 收托盘后自动拉长采样间隔，录屏预览与音频回路按需启停，后台占用进一步压低。
- 📊 **实时监测**：CPU / GPU 温度、功耗、占用率、频率、风扇转速与内存详情，1 秒级采样刷新。
- 🌀 **散热直控**：EC 直通切换风扇曲线（静音 / 均衡 / 冷却 / G 模式），写完回读固件交叉校验，界面标注「立即生效 / 重启后生效」。
- 🎮 **显卡与核心**：混合输出 / 独显直连切换，可用核心数、Speed Shift 可调。
- 🔋 **电池与充电**：健康度（设计容量 / 满充容量 / 循环次数），五种充电策略，支持自定义充电起止区间。
- 🎨 **键盘背光**：亮度档位（关闭 / 微亮 / 明亮）与交流电 / 电池两套超时可直接写入；常亮 / 呼吸 / 波浪 / 流光 / 彩虹 等灯效方案可保存与载入，动态特效由 Alienware 灯效控制器执行、本程序不下发；BIOS 暴露分区颜色属性的机型可按区写静态色。
- 🔌 **设备开关**：摄像头 / 麦克风 / 网卡 / 蓝牙 / 扬声器一键开关；机身 G 键可学习绑定。
- 🎥 **内置录屏**：全屏与区域框选采集，输出 MP4；系统声 / 麦克风可分别选择采集设备并记忆，画面比例可选，编码只走硬件编码器（NVENC / AMF / MF），支持 H.264 / H.265 / AV1，不再使用软件编码；分辨率、比例、帧率按本机显示器与显卡能力自适应，首帧预热即出画面、成片无开头黑帧；成片每秒一个关键帧、moov 前置，兼容主流播放器二次起播，悬浮停止窗一键结束录制。
- 🔒 **离线隐私**：平时不联网，配置与诊断只留本机，诊断文本一键复制导出，删除即清理。

## 实测硬件

- **机型**：Dell G 系列游戏本（G15 5511）
- **平台**：Intel 酷睿 + NVIDIA RTX Laptop，双通道内存
- **运行开销**：空载单核约 0.2%，内存约 185 MB，20 线程（最小化后台 18 线程）；无网络连接、无后台服务

## 安装运行

1. 在 [Releases](https://github.com/skt1-zed/DellG15Console/releases/latest) 下载 `DellG15Console-win-x64.zip`，解压后运行 `bin\64bit\DellG15Console.exe`。
2. 双击启动；程序请求管理员权限（读取传感器、写 BIOS 属性需要）。拒绝提权时进入只读模式，CPU 温度/功耗/实时频率可能受限，写操作置灰。
3. 系统要求：Windows 10 / 11 x64；自包含部署，目标机无需安装 .NET 运行时。

## 适用机型与限制

- 面向 Dell G 系列的 BIOS 属性接口；非戴尔机器自动降级为只读展示。
- 独显直连等部分 BIOS 项切换后需重启生效，界面会明确标注。
- 风扇转速依赖 AWCC ACPI-WMI 接口；未提供该设备或未提权时显示 `--`，诊断文本会写明原因。
- 键盘灯效：亮度档位与超时走 BIOS 属性，任何 G 系列机型都可改；分区颜色与呼吸 / 波浪等动态特效需要 BIOS 暴露分区颜色属性或 Alienware 灯效控制器，两者都没有或多区控制器未接管时，颜色与特效控件置灰，方案仍可保存。

## 构建（开发者）

```bat
build.cmd
```

或手动发布（散文件自包含，非单文件；obs 内核 / 录制插件 / ffmpeg 随包便携布局）：

```bat
dotnet publish src\DellG15Console\DellG15Console.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=false -p:DebugType=None
```

产物为散文件便携整包（`bin\64bit` + `obs-plugins` / `data` / `tools`），再由 `scripts\layout-portable.ps1` 重排便携层级、打包为 zip；自包含，目标机无需装 .NET。
