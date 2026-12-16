# Dell G 系列控制台 · 发布站点（GitHub Pages + Releases）

公开、长期免费的应用发布下载站：主页由 GitHub Pages 托管，安装包 / 压缩包 / 更新清单作为 Release 附件分发，页面自动读取仓库最新 Release 的版本号、说明与下载链接。

## 目录结构

```
github-site/
└── index.html        # 发布主页（对接 Releases API，含与 AWCC 对照表）
```

主页为纯静态单文件，不依赖图片、外部字体或后端；「核心特性」按轻量离线、实时监测、散热与显卡、键盘背光、电池充电、设备与系统六条介绍功能；「运行环境」列出适用机型、系统要求与部署方式；「与 AWCC 对比」模块按安装形态、启动速度、资源占用、运行方式、控制范围、适用机型、数据留存七个维度对照，突出本应用轻量、离线、聚焦核心控制的特点。

## 应用本体怎么放上去

分两部分：**源码**进仓库（可选，不公开也可以），**安装包**走 Releases 附件供下载，网页主页对接 Releases API。

### A. 源码仓库（可选）

1. 在本地控制台源码目录初始化 git，产物与大二进制不要入库：

   ```bash
   cd DellG15Console
   git init
   # .gitignore 至少排除：dist/、bin/、obj/、*.exe、*.zip、SelfTest 产物
   git add .
   git commit -m "init: Dell G 系列控制台"
   ```

2. 在 GitHub 新建仓库（公开或私有均可；私有仓库的 Release 附件仅自己可见，对外分享下载请用公开仓库），按页面提示把本地推送上去，或直接用网页端上传源码文件。

### B. 安装包放到 Releases（对外下载入口）

1. 仓库 **Releases → Draft a new release**，tag 填 `v3.6.18`。
2. 附件上传：`DellG15Console.exe`、`DellG15Console-win-x64.zip`、`update-manifest.json`（单附件上限 2 GB，60 MB 级产物没问题）。
3. 发布后，附件会得到 `https://github.com/<owner>/<repo>/releases/download/<tag>/<文件名>` 形式的固定下载地址。
4. **更新清单地址要改**：`update-manifest.json` 里的 `url` 目前还是临时下载短链，放到 GitHub 后换成上面的 Release 附件地址；主页也会自动从 Releases API 读取附件，不必在网页里手填链接。

> 大二进制只放 Release 附件，不要提交进源码仓库，避免仓库膨胀。

## 一、新建 GitHub 仓库并上传站点

1. 登录 GitHub，新建一个 **Public** 仓库（公开仓库才能免费使用 Pages 并公开下载附件）。
2. 把 `github-site/` 内的 `index.html` 提交到仓库根目录（也可放到 `docs/` 目录或 `main` 分支根目录，按下一步 Pages 来源选择）。
3. 打开 `index.html`，把脚本顶部的仓库配置改成你的信息：

   ```js
   const REPO = { owner: "你的用户名", repo: "仓库名" };
   ```

## 二、开启 GitHub Pages

1. 仓库 **Settings → Pages**。
2. **Source** 选择 `Deploy from a branch`，分支选 `main`，目录选 `/ (root)`（若站点放在 `docs/` 则选 `/docs`），保存。
3. 等待片刻后，站点地址为：

   ```
   https://<你的用户名>.github.io/<仓库名>/
   ```

   该地址长期有效，可直接对外分享。

## 三、发布第一个 Release（上传安装包）

1. 仓库 **Releases → Draft a new release**。
2. **Choose a tag** 填版本号，如 `v3.6.18`（页面会自动去掉 `v` 前缀）。
3. 标题填版本名，**Description** 按条目写更新说明，每行一条。
4. 在附件区上传：
   - `DellG15Console.exe`（主程序）
   - `DellG15Console-win-x64.zip`（完整安装包）
   - `update-manifest.json`（更新清单，可选）
5. **Description** 里可附上 SHA256，方便访客校验。页面会按出现顺序把前两个 64 位哈希分别匹配给 exe 和 zip：

   ```
   充电区间固件边界倒序兜底，避免取值异常。
   AWCC 风扇 / 散热设备句柄退出时释放。

   exe SHA256: efdfcf31817e0feda20dfc79ea987e651b3b53df41c78fad2800f51bece5e119
   zip SHA256: 375b96d64022cb676f34bc4d011f785de36b2329443ff369d0c4508ca0811cb7
   ```

6. 点 **Publish release**。主页打开后会自动读取这个最新 Release 并更新版本号、说明和下载链接。

## 四、后续更新版本

1. 构建好新的 exe / zip / manifest。
2. 在 Releases 新建一个 tag（如 `v3.6.18`），上传新附件并写说明。
3. 发布后主页自动指向最新 Release，无需改动网页；历史版本仍可在仓库 Releases 页下载。

## 约定与注意事项

- **文件识别规则**：页面按扩展名匹配附件——`.exe` 为主程序，`.zip` 为安装包，`.json` 为更新清单。请保持文件名以对应扩展名结尾。
- **公开可见**：仓库公开后，Release 附件和页面任何人可下载；请确认产物不含隐私信息后再发布。
- **API 限流**：未登录访问 GitHub API 有每小时限额，访客量小时足够；页面在拉取失败时会显示内置兜底内容，不会白屏。
- **国内访问**：GitHub Pages 与 Releases 在国内访问速度可能不稳，属平台限制；页面本身不依赖外部后端或数据库。
- **历史版本**：主页不展示历史更新日志；过往版本以仓库 Releases 页为准。
