# 文件右键菜单的默认应用与资源管理器命令

## 右键后的行为

搜索结果和空间分析中的真实文件、文件夹共用以下规则。鼠标右键、菜单键和 Shift+F10 打开的菜单只有一层。各视图原有命令、快捷键和选区规则保持不变，空间分析保留「临时排除」。

1. 立即显示原有菜单，第一项为「打开」。用户可以直接点击、按 Enter 或关闭菜单。按设置分别在后台查询默认应用与资源管理器命令，两项互不等待。
2. 单选文件且能确定默认应用时，只更新第一项的文字，例如「用 Visual Studio Code 打开」。文件夹、多选、无关联、系统只返回应用选择器或查询失败时保留「打开」。实际操作继续交给 Windows，双击、Enter 和「打开方式…」沿用现有行为。
3. 只接入资源管理器中原本就能一键执行的一级命令，例如文件夹的「通过 Code 打开」。跳过带子菜单的入口及其全部子命令，不增加「更多选项」。可用命令按系统顺序一次显示在原有命令下方，用分隔线隔开。下方空间不足时整组向上展开，原有按钮保持原位。没有可用命令时不显示分隔线。
4. 加载期间保持原有按钮的行高和键盘焦点，避免指针下的命令发生变化。长名称单行省略并可查看全文。根据窗口剩余空间决定扩展区的可见高度，超出可用高度时支持滚动和键盘导航。
5. 关闭菜单、切换目标或选区变化后，丢弃旧查询结果。查询慢或失败不影响已有操作。点击原有命令无需等待后台查询完成。

## 设置

「设置 → 通用」提供两个默认开启的独立选项，沿用「保存并应用」和现有中英文界面。关闭某项后，下一次打开菜单时不发起对应查询。两项关闭时沿用现有菜单。

- 在右键菜单中显示默认打开程序名称
- 在右键菜单中显示资源管理器命令

## Windows 接入

只在打开菜单时按需查询，避免在搜索、翻页或绘制树图时逐项访问 Shell。通过 [Windows 文件关联查询](https://learn.microsoft.com/en-us/windows/win32/api/shlwapi/nf-shlwapi-assocquerystringw) 获取默认应用显示名。查询成功也可能得到系统选择器，应依据关联信息判断，避免依赖某种语言的显示文字。

复用现有 Shell 条目标识、目标身份核对和文件操作错误反馈。通过当前选区的 [IContextMenu](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-icontextmenu) 获取经典菜单命令。按 [Shell 命令名](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-icontextmenu-getcommandstring) 识别已有操作并去重。命令按本次菜单和选区绑定，执行前复核目标，交由原 Shell 菜单执行。多选只展示适用于整个选区的命令。无法取得整组选区的菜单时，保留应用原有操作。

仅枚举经典菜单的第一层，跳过子菜单、分隔符、禁用项和没有可读名称的条目。[GetUIObjectOf](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ishellfolder-getuiobjectof) 使用同一父目录下的相对子项，跨目录多选时保留原有操作。Windows 11 新式菜单独有的命令不保证能从经典菜单取得。

菜单首次请求时启动独立的 [STA 线程](https://learn.microsoft.com/en-us/windows/win32/com/single-threaded-apartments)。菜单创建、命令执行和资源释放都在这条线程上完成，等待用户操作期间通过 [MsgWaitForMultipleObjectsEx](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-msgwaitformultipleobjectsex) 同时接收菜单请求和窗口消息。空间分析随结果传回卷名，与目录或文件引用号及无损路径键共同标识操作目标。

## 验收

- 分别延迟两类查询，验证「打开」立即可用、后返回的一项不影响另一项、更新后原按钮仍可在原位置点击。覆盖窗口边缘、长名称、键盘焦点与菜单滚动。
- 验证单个文件、文件夹、无关联文件、切换默认应用、多选、快速切换目标、关闭后重开和同路径目标替换。旧查询不得覆盖新菜单或作用于新目标。
- 用同时包含直接命令、子菜单和已有操作的菜单验证筛选与去重。直接命令可单击执行，子菜单及其子命令均不出现，两个视图各自的原有操作仍可用。
- 核对两个开关的四种组合、保存后重新启动的状态以及关闭时不发起相应查询。
- 需要窗口交互的验证在独立 Windows 测试桌面或虚拟机中进行。
