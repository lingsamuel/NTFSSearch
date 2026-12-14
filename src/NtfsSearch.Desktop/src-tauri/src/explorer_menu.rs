use crate::{
    localization::{error, text},
    shell_files::{verified_paths, ItemIdList, OleApartment},
};
use std::{
    collections::HashSet,
    mem::size_of,
    os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
    path::PathBuf,
    sync::{
        atomic::{AtomicU32, Ordering},
        mpsc, Arc, OnceLock,
    },
};
use tauri::{
    async_runtime::{channel, Sender},
    WebviewWindow,
};
use windows::{
    core::{Owned, Result as WinResult, PCSTR, PSTR, PWSTR},
    Win32::{
        Foundation::{HANDLE, HWND, WAIT_FAILED},
        System::Threading::{CreateEventW, SetEvent, INFINITE},
        UI::{
            Shell::{
                IContextMenu, ILFindLastID, IShellFolder, SHBindToParent, CMF_NORMAL,
                CMINVOKECOMMANDINFO, GCS_VERBW, SEE_MASK_NOASYNC,
            },
            WindowsAndMessaging::{
                CreatePopupMenu, DispatchMessageW, GetMenuItemCount, GetMenuItemInfoW,
                MsgWaitForMultipleObjectsEx, PeekMessageW, TranslateMessage, HMENU, MENUITEMINFOW,
                MFS_DISABLED, MFT_SEPARATOR, MIIM_FTYPE, MIIM_ID, MIIM_STATE, MIIM_STRING,
                MIIM_SUBMENU, MSG, MWMO_INPUTAVAILABLE, PM_REMOVE, QS_ALLINPUT, SW_SHOWNORMAL,
            },
        },
    },
};

const FIRST_ID: u32 = 1;
const LAST_ID: u32 = 0x7fff;
type Commands = Vec<(u32, String, String)>;
type Icons = Vec<(u32, String)>;

/// 菜单和命令偏移量只在创建它们的 STA 及本次选区内有效。
enum Request {
    Open {
        id: u32,
        hwnd: isize,
        keys: Vec<String>,
        disabled: HashSet<String>,
        reply: Sender<Commands>,
    },
    Icons {
        id: u32,
        reply: Sender<Icons>,
    },
    Finish {
        id: u32,
        command: Option<u32>,
        reply: Sender<Result<(), String>>,
    },
}

static CURRENT: AtomicU32 = AtomicU32::new(0);

/// 仅在首次请求时启动一个 Shell 线程。慢扩展不能阻塞主窗口或默认应用查询。
fn dispatch(request: Request) -> Result<(), String> {
    static WORKER: OnceLock<Option<(mpsc::Sender<Request>, Arc<OwnedHandle>)>> = OnceLock::new();
    let (sender, wake) = WORKER
        .get_or_init(|| {
            let event = unsafe { CreateEventW(None, false, false, None) }.ok()?;
            let wake = Arc::new(unsafe { OwnedHandle::from_raw_handle(event.0) });
            let listener = wake.clone();
            let (tx, rx) = mpsc::channel();
            std::thread::Builder::new()
                .name("Shell menu".into())
                .spawn(move || run(rx, &listener))
                .ok()?;
            Some((tx, wake))
        })
        .as_ref()
        .ok_or_else(|| text("native.fileOperation.unavailable"))?;
    sender
        .send(request)
        .map_err(|_| text("native.fileOperation.unavailable"))?;
    unsafe { SetEvent(HANDLE(wake.as_raw_handle())) }
        .map_err(|e| error("native.explorer.failed", e))
}

#[tauri::command]
pub(crate) async fn explorer_commands(
    window: WebviewWindow,
    id: u32,
    keys: Vec<String>,
    disabled: HashSet<String>,
) -> Result<Commands, String> {
    let hwnd = window.hwnd().map_err(|e| e.to_string())?.0 as isize;
    let (reply, mut result) = channel(1);
    CURRENT.store(id, Ordering::Release);
    dispatch(Request::Open {
        id,
        hwnd,
        keys,
        disabled,
        reply,
    })?;
    Ok(result.recv().await.unwrap_or_default())
}

/// 文字返回后再读取图标。只把本次选区可见命令的像素传给前端。
#[tauri::command]
pub(crate) async fn explorer_menu_icons(id: u32) -> Result<Icons, String> {
    let (reply, mut result) = channel(1);
    dispatch(Request::Icons { id, reply })?;
    Ok(result.recv().await.unwrap_or_default())
}

/// 关闭菜单也要通知 STA 释放扩展。只允许执行当前显示过的命令。
#[tauri::command]
pub(crate) async fn finish_explorer_menu(id: u32, command: Option<u32>) -> Result<(), String> {
    let (reply, mut result) = channel(1);
    let _ = CURRENT.compare_exchange(id, 0, Ordering::AcqRel, Ordering::Acquire);
    dispatch(Request::Finish { id, command, reply })?;
    result
        .recv()
        .await
        .ok_or_else(|| text("native.fileOperation.unavailable").to_owned())?
}

fn run(receiver: mpsc::Receiver<Request>, wake: &OwnedHandle) {
    let Ok(_ole) = OleApartment::enter() else {
        return;
    };
    let mut active = None;
    while let Some(request) = next_request(&receiver, HANDLE(wake.as_raw_handle())) {
        match request {
            Request::Open {
                id,
                hwnd,
                keys,
                disabled,
                reply,
            } => {
                // 快速连续右击时跳过排队的过期选区，避免逐个加载扩展。
                if CURRENT.load(Ordering::Acquire) != id {
                    continue;
                }
                active = None;
                let hwnd = HWND(hwnd as _);
                let Some((context, menu)) = verified_paths(&keys)
                    .ok()
                    .and_then(|paths| selection_menu(hwnd, &paths))
                else {
                    continue;
                };
                let commands = direct_commands(*menu, &context, &disabled);
                if commands.is_empty() || CURRENT.load(Ordering::Acquire) != id {
                    continue;
                }
                let ids: Vec<_> = commands.iter().map(|(offset, ..)| *offset).collect();
                if reply.try_send(commands).is_ok() {
                    active = Some((id, hwnd, keys, context, menu, ids));
                }
            }
            Request::Icons { id, reply } => {
                if let Some((_, _, _, _, menu, ids)) = active.as_ref().filter(|entry| entry.0 == id)
                {
                    let offsets = ids
                        .iter()
                        .copied()
                        .take_while(|_| CURRENT.load(Ordering::Acquire) == id);
                    let _ =
                        reply.try_send(crate::menu_icons::command_icons(**menu, FIRST_ID, offsets));
                }
            }
            Request::Finish { id, command, reply } => {
                let Some((_, hwnd, keys, context, _menu, ids)) =
                    active.take_if(|entry| entry.0 == id)
                else {
                    let _ = reply.try_send(if command.is_some() {
                        Err(text("native.fileOperation.unavailable").into())
                    } else {
                        Ok(())
                    });
                    continue;
                };
                let response = match command {
                    None => Ok(()),
                    Some(offset) if ids.contains(&offset) => verified_paths(&keys).and_then(|_| {
                        // MAKEINTRESOURCEA 使用低 16 位表示 QueryContextMenu 分配的命令偏移。
                        invoke_command(&context, hwnd, PCSTR(offset as usize as _))
                            .map_err(|e| error("native.explorer.failed", e))
                    }),
                    _ => Err(text("native.fileOperation.unavailable").into()),
                };
                let _ = reply.try_send(response);
            }
        }
    }
}

/// STA 等待选区或用户操作期间也要分发 Shell 消息。一次唤醒可能对应多笔排队的请求。
fn next_request(receiver: &mpsc::Receiver<Request>, wake: HANDLE) -> Option<Request> {
    loop {
        if let Ok(request) = receiver.try_recv() {
            return Some(request);
        }
        unsafe {
            if MsgWaitForMultipleObjectsEx(
                Some(&[wake]),
                INFINITE,
                QS_ALLINPUT,
                MWMO_INPUTAVAILABLE,
            ) == WAIT_FAILED
            {
                return None;
            }
            let mut message = MSG::default();
            while PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }
}

fn selection_menu(hwnd: HWND, paths: &[PathBuf]) -> Option<(IContextMenu, Owned<HMENU>)> {
    let parent = paths.first()?.parent()?;
    // GetUIObjectOf 的每个子标识都相对于同一父目录。跨目录时不能拿首项冒充整个选区。
    if !paths.iter().all(|path| path.parent() == Some(parent)) {
        return None;
    }
    let items = ItemIdList::from_paths(paths).ok()?;
    let folder: IShellFolder = unsafe { SHBindToParent(items[0].as_ptr(), None) }.ok()?;
    let ids: Vec<_> = items
        .iter()
        .map(|item| unsafe { ILFindLastID(item.as_ptr()).cast_const() })
        .collect();
    let context: IContextMenu = unsafe { folder.GetUIObjectOf(hwnd, &ids, None) }.ok()?;
    let menu = query_menu(&context).ok()?;
    Some((context, menu))
}

/// 剪贴板和可见菜单共用 Windows 的命令编号与原生菜单生命周期。
pub(crate) fn query_menu(context: &IContextMenu) -> WinResult<Owned<HMENU>> {
    unsafe {
        let menu = Owned::new(CreatePopupMenu()?);
        context
            .QueryContextMenu(*menu, 0, FIRST_ID, LAST_ID, CMF_NORMAL)
            .ok()?;
        Ok(menu)
    }
}

/// verb 为 Shell 内置动词或当前菜单内已验证的命令偏移。调用期间保留菜单及其 COM 对象。
pub(crate) fn invoke_command(context: &IContextMenu, hwnd: HWND, verb: PCSTR) -> WinResult<()> {
    unsafe {
        context.InvokeCommand(&CMINVOKECOMMANDINFO {
            cbSize: size_of::<CMINVOKECOMMANDINFO>() as u32,
            fMask: SEE_MASK_NOASYNC,
            hwnd,
            lpVerb: verb,
            nShow: SW_SHOWNORMAL.0,
            ..Default::default()
        })
    }
}

fn direct_commands(menu: HMENU, context: &IContextMenu, disabled: &HashSet<String>) -> Commands {
    (0..unsafe { GetMenuItemCount(Some(menu)) })
        .filter_map(|index| read_command(menu, index as u32))
        .filter_map(|(offset, label)| {
            let key = command_key(&command_verb(context, offset), &label)?;
            (!disabled.contains(&key)).then_some((offset, label, key))
        })
        .collect()
}

fn read_command(menu: HMENU, index: u32) -> Option<(u32, String)> {
    let mut item = MENUITEMINFOW {
        cbSize: size_of::<MENUITEMINFOW>() as u32,
        fMask: MIIM_ID | MIIM_FTYPE | MIIM_STATE | MIIM_SUBMENU | MIIM_STRING,
        ..Default::default()
    };
    unsafe { GetMenuItemInfoW(menu, index, true, &mut item) }.ok()?;
    if !item.hSubMenu.is_invalid()
        || item.fType.0 & MFT_SEPARATOR.0 != 0
        || item.fState.0 & MFS_DISABLED.0 != 0
        || item.cch == 0
        || !(FIRST_ID..=LAST_ID).contains(&item.wID)
    {
        return None;
    }
    let mut buffer = vec![0u16; item.cch as usize + 1];
    item.dwTypeData = PWSTR(buffer.as_mut_ptr());
    item.cch = buffer.len() as u32;
    unsafe { GetMenuItemInfoW(menu, index, true, &mut item) }.ok()?;
    let name = String::from_utf16_lossy(&buffer[..item.cch as usize]);
    // Shell 用 & 标记助记键，&& 表示字面量。制表符后是原生菜单的快捷键说明。
    let name = name.split('\t').next()?.trim();
    // 本地化菜单常将助记键单独放在末尾，例如“属性(&R)”。自绘菜单没有这组快捷键。
    let name = match name.rsplit_once("(&") {
        Some((label, suffix))
            if suffix.len() == 2
                && suffix.ends_with(')')
                && suffix.as_bytes()[0].is_ascii_alphanumeric() =>
        {
            label
        }
        _ => name,
    };
    let mut chars = name.chars();
    let mut label = String::new();
    while let Some(c) = chars.next() {
        if c == '&' {
            if let Some(next) = chars.next() {
                label.push(next);
            }
        } else {
            label.push(c);
        }
    }
    let label = label.trim();
    (!label.is_empty()).then(|| (item.wID - FIRST_ID, label.to_owned()))
}

fn command_verb(context: &IContextMenu, offset: u32) -> String {
    let mut buffer = [0u16; 256];
    // 扩展可以只支持编号调用。缺少规范动词时仍保留可直接执行的命令。
    if unsafe {
        context.GetCommandString(
            offset as usize,
            GCS_VERBW,
            None,
            PSTR(buffer.as_mut_ptr().cast()),
            buffer.len() as u32,
        )
    }
    .is_err()
    {
        return String::new();
    }
    let length = buffer
        .iter()
        .position(|&unit| unit == 0)
        .unwrap_or(buffer.len());
    String::from_utf16_lossy(&buffer[..length])
}

// 编号随选区变化，只用来执行本次命令。没有规范名的扩展按完整标题识别，避免与同名动词混淆。
fn command_key(verb: &str, label: &str) -> Option<String> {
    if verb.is_empty() {
        // Windows 字体安装等处理程序仅提供标题。只有缺少动词时才比对完整的系统菜单文字。
        if matches!(
            label.to_ascii_lowercase().as_str(),
            "安装"
                | "为所有用户安装"
                | "install"
                | "install for all users"
                | "编辑"
                | "预览"
                | "打印"
                | "设置为桌面背景"
                | "edit"
                | "preview"
                | "print"
                | "set as desktop background"
        ) {
            return None;
        }
        return Some(format!("title:{label}"));
    }
    let verb = verb.to_ascii_lowercase();
    (!hidden_verb(&verb)).then(|| format!("verb:{verb}"))
}

// opencontaining 定位快捷方式指向的目标，runas 用于管理员启动，保留这两项供用户单独设置。
fn hidden_verb(verb: &str) -> bool {
    matches!(
        verb.strip_prefix("windows.").unwrap_or(verb),
        "open"
            | "openas"
            | "openwith"
            | "cut"
            | "copy"
            | "copyaspath"
            | "rename"
            | "delete"
            | "properties"
            | "previousversions"
            | "pintohome"
            | "unpinfromhome"
            | "pintohomefile"
            | "unpinfromhomefile"
            | "pintostartscreen"
            | "unpinfromstartscreen"
            | "paste"
            | "pastelink"
            | "link"
            | "modernshare"
            | "modernshareflyout"
            | "share"
            | "edit"
            | "preview"
            | "print"
            | "printto"
            | "setdesktopwallpaper"
            | "rotate90"
            | "rotate270"
            | "runasuser"
            | "troubleshoot"
            | "powershell.run"
            | "powershell"
            | "cmd"
            | "explore"
            | "find"
            | "openfilelocation"
            | "opensearch.openfilelocation"
            | "opennew"
            | "opennewtab"
            | "opennewwindow"
            | "opennewprocess"
            | "play"
            | "playall"
            | "playmusic"
            | "enqueue"
            | "slideshow"
            | "extract"
            | "compressedfile.extract"
            | "compressedfolder.extract"
            | "compresseditem.extract"
            | "zip"
            | "mount"
            | "burn"
            | "discimage.burn"
            | "install"
            | "installallusers"
            | "repair"
            | "uninstall"
            | "taskbarpin"
            | "taskbarunpin"
            | "removeproperties"
            | "includeinlibrary"
            | "sendto"
            | "addtofavorites"
            // “询问 Copilot”在经典菜单中以 GUID 作为规范命令名。
            | "{db6bacb1-fc31-4b28-9c53-7240a4f98404}"
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::{
        core::w,
        Win32::UI::WindowsAndMessaging::{
            AppendMenuW, MF_DISABLED, MF_POPUP, MF_SEPARATOR, MF_STRING,
        },
    };

    #[test]
    fn filters_system_actions_without_hiding_unrelated_extensions() {
        for name in [
            "properties",
            "PreviousVersions",
            "PinToStartScreen",
            "UnpinFromStartScreen",
            "pintohome",
            "UnpinFromHome",
            "Windows.PinToHomeFile",
            "unpinfromhomefile",
            "paste",
            "Windows.PasteLink",
            "link",
            "Windows.ModernShare",
            "Windows.CopyAsPath",
            "Edit",
            "preview",
            "Windows.print",
            "setdesktopwallpaper",
            "Troubleshoot",
            "Windows.PowerShell.Run",
            "Windows.OpenSearch.openfilelocation",
            "Enqueue",
            "play",
            "extract",
            "install",
            "Repair",
            "Uninstall",
            "{DB6BACB1-FC31-4B28-9C53-7240A4F98404}",
        ] {
            assert_eq!(command_key(name, "示例"), None, "{name}");
        }
        for name in [
            "",
            "git_shell",
            "VSCode",
            "runas",
            "opencontaining",
            "Windows.Shortcut.opencontaining",
            "EditWithApp",
            "ShareWithApp",
            "CreateLinkInApp",
            "{DB6BACB1-FC31-4B28-9C53-7240A4F98405}",
        ] {
            assert!(command_key(name, "示例").is_some(), "{name}");
        }
    }

    #[test]
    fn preference_keys_use_verbs_before_exact_titles() {
        assert_eq!(
            command_key("VSCode", "通过 Code 打开"),
            command_key("vscode", "Open with Code")
        );
        assert_ne!(command_key("VSCode", "Code"), command_key("", "VSCode"));
        assert_ne!(command_key("", "Code"), command_key("", "Code (Auto)"));
        assert_eq!(command_key("", "为所有用户安装"), None);
        assert_eq!(
            command_key("third.party", "安装").as_deref(),
            Some("verb:third.party")
        );
    }

    #[test]
    fn only_enabled_top_level_commands_keep_their_original_offsets() -> WinResult<()> {
        unsafe {
            let menu = Owned::new(CreatePopupMenu()?);
            let submenu = CreatePopupMenu()?;
            AppendMenuW(*menu, MF_POPUP, submenu.0 as usize, w!("压缩"))?;
            AppendMenuW(submenu, MF_STRING, 2, w!("子命令"))?;
            AppendMenuW(*menu, MF_DISABLED, 3, w!("不可用"))?;
            AppendMenuW(*menu, MF_SEPARATOR, 0, None)?;
            AppendMenuW(*menu, MF_STRING, 9, w!("使用 &A && B 打开(&K)\tCtrl+K"))?;
            let commands: Vec<_> = (0..4)
                .filter_map(|index| read_command(*menu, index))
                .collect();
            assert_eq!(commands, [(8, "使用 A & B 打开".to_owned())]);
        }
        Ok(())
    }
}
