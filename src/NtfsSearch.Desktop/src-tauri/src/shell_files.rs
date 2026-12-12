use crate::localization::{error as localized_error, format as localized_format, text};
use base64::{engine::general_purpose::STANDARD, Engine};
use std::{
    ffi::OsString,
    fs,
    mem::size_of,
    os::windows::{
        ffi::{OsStrExt, OsStringExt},
        fs::OpenOptionsExt,
        io::AsRawHandle,
    },
    path::{Path, PathBuf},
    ptr,
};
use tauri::{async_runtime::channel, WebviewWindow};
use windows::{
    core::{Result, HRESULT, PCWSTR},
    Win32::{
        Foundation::{ERROR_CANCELLED, HANDLE, HWND},
        Storage::FileSystem::{
            FileIdInfo, GetFileInformationByHandleEx, GetFinalPathNameByHandleW,
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_ID_INFO,
            VOLUME_NAME_GUID,
        },
        System::{
            Com::{CoCreateInstance, IDataObject, CLSCTX_INPROC_SERVER},
            Ole::{OleInitialize, OleUninitialize},
        },
        UI::Shell::{
            Common::ITEMIDLIST, FileOperation, IFileOperation, ILFree, SHCreateDataObject,
            SHCreateShellItemArrayFromIDLists, SHMultiFileProperties, SHObjectProperties,
            SHParseDisplayName, COPYENGINE_E_USER_CANCELLED, FILEOPERATION_FLAGS, SHOP_FILEPATH,
        },
    },
};

pub(crate) struct OleApartment;

impl OleApartment {
    pub(crate) fn enter() -> Result<Self> {
        unsafe { OleInitialize(None)? };
        Ok(Self)
    }
}

impl Drop for OleApartment {
    fn drop(&mut self) {
        unsafe { OleUninitialize() };
    }
}

pub(crate) struct ItemIdList(*mut ITEMIDLIST);

impl ItemIdList {
    pub(crate) fn from_path(path: &Path) -> Result<Self> {
        let wide: Vec<_> = path.as_os_str().encode_wide().chain([0]).collect();
        let mut id = ptr::null_mut();
        unsafe { SHParseDisplayName(PCWSTR(wide.as_ptr()), None, &mut id, 0, None)? };
        Ok(Self(id))
    }

    pub(crate) fn from_paths(paths: &[PathBuf]) -> Result<Vec<Self>> {
        paths.iter().map(|path| Self::from_path(path)).collect()
    }

    pub(crate) fn as_ptr(&self) -> *const ITEMIDLIST {
        self.0.cast_const()
    }
}

impl Drop for ItemIdList {
    fn drop(&mut self) {
        unsafe { ILFree(Some(self.0)) };
    }
}

/// 拖放与合并属性均以桌面为父级，使用绝对 PIDL 表示跨目录选区。
/// 拖放缺少 PIDL 时可先建空对象，再填入路径列表。
pub(crate) fn shell_data_object(ids: Option<&[*const ITEMIDLIST]>) -> Result<IDataObject> {
    let desktop = ITEMIDLIST::default();
    let folder = ids.map(|_| ptr::from_ref(&desktop));
    unsafe { SHCreateDataObject(folder, ids, None) }
}

/// 常驻属性独立于扩展菜单，在窗口 STA 核对整个选区后只打开一个系统窗口。
#[tauri::command]
pub(crate) async fn file_properties(
    window: WebviewWindow,
    keys: Vec<String>,
) -> std::result::Result<(), String> {
    if keys.is_empty() {
        return Err(text("native.fileOperation.unavailable").into());
    }
    on_window_thread(window, keys, "native.properties.failed", |hwnd, paths| {
        if let [path] = paths {
            let wide: Vec<_> = path.as_os_str().encode_wide().chain([0]).collect();
            return unsafe {
                SHObjectProperties(Some(hwnd), SHOP_FILEPATH, PCWSTR(wide.as_ptr()), None).ok()
            };
        }
        let items = ItemIdList::from_paths(paths)?;
        let ids: Vec<_> = items.iter().map(ItemIdList::as_ptr).collect();
        let data = shell_data_object(Some(&ids))?;
        unsafe { SHMultiFileProperties(&data, 0) }
    })
    .await
}

/// 与后端的路径标识约定一致，保留单独的 UTF-16 代理项和原路径写法。
pub(crate) fn decode_path(key: &str) -> std::result::Result<PathBuf, String> {
    let bytes = STANDARD
        .decode(key)
        .map_err(|_| text("native.filePath.invalidKey").to_owned())?;
    if bytes.len() % 2 != 0 {
        return Err(text("native.filePath.invalidKey").into());
    }
    let units: Vec<_> = bytes
        .chunks_exact(2)
        .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
        .collect();
    if units.contains(&0) {
        return Err(text("native.filePath.nullInPath").into());
    }
    let path = PathBuf::from(OsString::from_wide(&units));
    if !path.is_absolute() {
        return Err(text("native.filePath.absolutePathRequired").into());
    }
    Ok(path)
}

/// 通过同一只句柄取得卷 GUID 和完整 NTFS 文件引用号。重解析点操作的是链接本身。
pub(crate) fn file_identity(path: &Path) -> Option<String> {
    let file = fs::OpenOptions::new()
        .access_mode(0)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0 | FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(path)
        .ok()?;
    let handle = HANDLE(file.as_raw_handle());
    let mut info = FILE_ID_INFO::default();
    let mut name = vec![0u16; 512];
    let mut length;
    unsafe {
        GetFileInformationByHandleEx(
            handle,
            FileIdInfo,
            ptr::from_mut(&mut info).cast(),
            size_of::<FILE_ID_INFO>() as u32,
        )
        .ok()?;
        length = GetFinalPathNameByHandleW(handle, &mut name, VOLUME_NAME_GUID) as usize;
        if length >= name.len() {
            name.resize(length + 1, 0);
            length = GetFinalPathNameByHandleW(handle, &mut name, VOLUME_NAME_GUID) as usize;
        }
    }
    let name = name.get(..length)?;
    let end = name.iter().position(|&unit| unit == b'}' as u16)?;
    let volume = String::from_utf16(&name[..=end]).ok()?;
    let reference = u64::from_le_bytes(info.FileId.Identifier[..8].try_into().ok()?);
    Some(format!("{volume}\\|{reference:016X}"))
}

/// 与搜索结果的目标键对应。整组选区均核对成功后才可提交 Shell 操作。
pub(crate) fn verified_paths(keys: &[String]) -> std::result::Result<Vec<PathBuf>, String> {
    keys.iter()
        .map(|key| {
            let (identity, encoded) = key
                .rsplit_once('|')
                .ok_or_else(|| text("native.filePath.invalidKey"))?;
            let path = decode_path(encoded)?;
            if !file_identity(&path).is_some_and(|actual| actual.eq_ignore_ascii_case(identity)) {
                return Err(localized_format(
                    "native.filePath.changed",
                    &[("path", &path.to_string_lossy())],
                ));
            }
            Ok(path)
        })
        .collect()
}

/// 在窗口 STA 上核对排队期间可能变化的目标，再进入 Shell 的消息循环。
pub(crate) async fn on_window_thread<T: Send + 'static>(
    window: WebviewWindow,
    keys: Vec<String>,
    error_key: &'static str,
    action: impl FnOnce(HWND, &[PathBuf]) -> Result<T> + Send + 'static,
) -> std::result::Result<T, String> {
    let (completion, mut result) = channel(1);
    let owner = window.clone();
    window
        .run_on_main_thread(move || {
            let response = owner
                .hwnd()
                .map_err(|error| localized_error(error_key, error))
                .and_then(|hwnd| {
                    let paths = verified_paths(&keys)?;
                    OleApartment::enter()
                        .and_then(|_ole| action(hwnd, &paths))
                        .map_err(|error| localized_error(error_key, error))
                });
            let _ = completion.try_send(response);
        })
        .map_err(|error| localized_error(error_key, error))?;
    result
        .recv()
        .await
        .ok_or_else(|| localized_error(error_key, text("native.fileOperation.unavailable")))?
}

/// 在已初始化的 STA 上删除一批绝对 Shell 条目，返回 Shell 是否中止了任意一项。
pub(crate) fn delete_items(
    hwnd: HWND,
    ids: &[*const ITEMIDLIST],
    flags: FILEOPERATION_FLAGS,
) -> Result<bool> {
    let items = unsafe { SHCreateShellItemArrayFromIDLists(ids)? };
    perform_file_operation(hwnd, flags, |operation| unsafe {
        operation.DeleteItems(&items)
    })
}

/// 为文件操作设置对话框所有者，在 Shell 执行完后读取实际中止状态。
pub(crate) fn perform_file_operation(
    hwnd: HWND,
    flags: FILEOPERATION_FLAGS,
    enqueue: impl FnOnce(&IFileOperation) -> Result<()>,
) -> Result<bool> {
    unsafe {
        let operation: IFileOperation =
            CoCreateInstance(&FileOperation, None, CLSCTX_INPROC_SERVER)?;
        operation.SetOwnerWindow(hwnd)?;
        operation.SetOperationFlags(flags)?;
        enqueue(&operation)?;
        let performed = operation.PerformOperations();
        let aborted = operation.GetAnyOperationsAborted();
        performed?;
        Ok(aborted?.as_bool())
    }
}

pub(crate) fn operation_completed(result: Result<bool>) -> Result<bool> {
    match result {
        Ok(aborted) => Ok(!aborted),
        Err(error)
            if error.code() == COPYENGINE_E_USER_CANCELLED
                || error.code() == HRESULT::from_win32(ERROR_CANCELLED.0) =>
        {
            Ok(false)
        }
        Err(error) => Err(error),
    }
}
