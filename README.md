# ScreenshotTool

轻量级 Windows 桌面截图工具（C# WPF / .NET 8），单文件、免安装。

除了常规的截图标注，它还支持**钉住截图后继续操作电脑**，以及**直接提取图中的文字**（PP-OCRv4，代码 / 中英混排都能识别）。

## 功能

### 截图

- 常驻置顶小浮条，一键截图，位置自动记忆
- 全屏半透明遮罩 + 拖拽矩形选区，实时显示尺寸，Esc 取消
- 选区期间画面静止（冻结层），拖动选区不会跟着鼠标跑，选区内容与屏幕所见完全一致
- 多显示器、高 DPI（200%）适配
- PNG 自动保存：`截图_yyyyMMdd_HHmmss.png`，重名自动追加序号
- 保存位置可自定义；可选全局快捷键（默认不启用，绑定前自动检测占用冲突）
- 单实例运行；无托盘、无自启，保持精简

### 编辑

| 工具 | 说明 |
| --- | --- |
| 指针 | 拖动整张截图改变位置；点一下已提交的文字可以重新编辑 |
| 画笔 | 9 色色板 + 3 档粗细（2 / 4 / 8 px） |
| 橡皮 | 擦掉标注、恢复原图像素，3 档粗细（10 / 20 / 40 px） |
| 文字 | 拖出一个文字框输入，6 色调色板 |
| 提取文字 | 识别选区内的文字，结果可一键复制 |
| 钉住范围 | 锁定取景并放开桌面，图片置顶显示，之后可以正常操作电脑 |
| 保存 / 取消 | 保存（Enter）/ 取消（Esc） |

**文字框**：整块拖动移动位置；拖四边、四角等比缩放，字号随框一起放大缩小，不会出现框变大了字还挤在角落的情况。文字框和图一起缩放，相对位置保持不变。

**钉住范围**：截图时屏幕被遮罩冻住，点「钉住」后遮罩撤掉，桌面回到实时画面，图片浮在最上层，你可以一边看图一边操作电脑。钉住之后取景范围就固定了——因为屏幕内容已经变了，再调范围和画面就对不上。

**拉伸的两态**：还没钉住时，拖四边是改取景范围（重新框选屏幕上的内容）；钉住、或者图片已经被拖动/缩放过之后，拖四边是等比缩放整张图，文字同步缩放。

### 文字提取（OCR）

- 主引擎 **PP-OCRv4**（ONNX Runtime），检测 + 识别都在本地跑，不联网、不上传图片
- 兜底引擎 Tesseract（PP-OCR 初始化失败时自动退回）
- 识别前会抹掉视频里的红框、表格线等干扰线条，避免被当成笔画
- 针对代码截图做了修正：`0x` 前缀统一（模型容易把带斜杠的 0 认成 O）、代码行的全角标点还原成半角
- 同一视觉行的碎片会按行合并后再识别，不会把一行代码拆成好几行
- 结果面板只读，点「复制」拿全文

## 下载

前往 [Releases](https://github.com/piaoliuping14/ScreenshotTool/releases/latest) 下载 `ScreenshotTool.exe`（单文件版，约 100 MB，已内置运行时和 OCR 模型）。

保存到任意文件夹（如 `桌面` 或 `D:\工具\`）双击即可使用，无需安装；删除文件即卸载。

> **国内下载慢？**
> - 加速直链：[ScreenshotTool.exe 加速下载](https://ghfast.top/https://github.com/piaoliuping14/ScreenshotTool/releases/download/v0.2.0/ScreenshotTool.exe)
> - 通用方法：在任意 GitHub 下载链接前加 `https://ghfast.top/` 前缀即可加速（第三方公益代理，失效时可换 `https://gh-proxy.com/`）
> - 也可用多线程下载工具（IDM / Free Download Manager）下载原始链接

体积说明：v0.2.1 起 OCR 模型转为 fp16 半精度（rec 43 MB / det 2.3 MB），识别结果与原 fp32 服务版逐字符一致，exe 从 179 MB 瘦身到约 100 MB。模型全部打进 exe，运行时释放到 `%LOCALAPPDATA%\ScreenshotTool\`。

## 运行环境

- Windows 10（1809 及以上）/ Windows 11
- 免安装版不需要装 .NET；自行构建时需 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## 构建

```bash
dotnet build ScreenshotTool/ScreenshotTool.csproj -c Release
```

发布单文件 exe（自带运行时）：

```bash
dotnet publish ScreenshotTool/ScreenshotTool.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

OCR 模型放在 `ScreenshotTool/Assets/`，作为嵌入资源打进程序集：

| 文件 | 用途 | 大小 |
| --- | --- | --- |
| `ppocr_det.onnx` | PP-OCRv4 文字检测（fp16） | 2.3 MB |
| `ppocr_rec.onnx` | PP-OCRv4 文字识别服务版（fp16） | 43 MB |
| `ppocr_keys.txt` | 识别字典（6623 字） | 26 KB |
| `eng.traineddata` | Tesseract 英文兜底模型 | 3.9 MB |

## 使用

1. 启动后屏幕出现置顶浮条（可拖动，右键菜单可退出）
2. 点「截图」→ 拖拽选区 → 松手进入编辑器
3. 用工具栏标注、写字、提取文字；需要边看边操作电脑就点「钉住范围」
4. ✓ 保存（Enter）或 ✕ 取消（Esc）
5. ⚙ 设置：自定义保存位置、绑定截图快捷键

## 更新日志

### v0.2.1

- OCR 模型 fp16 半精度化：exe 从 179 MB 压缩到约 100 MB，识别结果与原版逐字符一致
- fp16 检测框精度略升，代码截图识别质量同步提升（下划线、循环语句识别更准）

### v0.2.0

- 新增文字工具：拖框输入、整块拖动、四边四角等比缩放，字号随框缩放
- 新增「提取图中文字」：PP-OCRv4 本地识别，行合并 + 代码修正，结果一键复制
- 新增「钉住范围」：锁定取景、放开桌面，图片置顶后可以正常操作电脑
- 新增冻结层：选区时画面静止，选区内容与所见一致
- 拉伸改为两态：未钉住改取景范围，钉住后等比缩放整图（文字同比）
- 工具栏图标全部改为自绘单色线条图标，窄选区下工具条自适应
- 指针工具现在可以点选已提交的文字重新编辑

### v0.1.0

- 首个版本：遮罩选区、画笔 / 橡皮编辑器、可选全局热键、PNG 自动保存

## License

[MIT](LICENSE)
