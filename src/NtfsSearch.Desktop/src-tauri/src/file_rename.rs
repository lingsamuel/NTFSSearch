use crate::{
    localization::text,
    shell_files::{on_window_thread, operation_completed, perform_file_operation, ItemIdList},
};
use tauri::WebviewWindow;
use windows::{
    core::PCWSTR,
    Win32::UI::Shell::{IShellItem, SHCreateItemFromIDList, FOFX_ADDUNDORECORD},
};

/// UI 提供单个新文件名，Windows 负责改名及相关确认。
pub(crate) async fn rename_file(
    window: WebviewWindow,
    key: String,
    name: &str,
) -> Result<bool, String> {
    if name.is_empty() || name.contains(['\0', '/', '\\']) {
        return Err(text("native.rename.fileNameRequired").into());
    }
    let name: Vec<_> = name.encode_utf16().chain([0]).collect();
    on_window_thread(
        window,
        vec![key],
        "native.rename.failed",
        move |hwnd, paths| {
            let id = ItemIdList::from_path(&paths[0])?;
            let item: IShellItem = unsafe { SHCreateItemFromIDList(id.as_ptr())? };
            operation_completed(perform_file_operation(
                hwnd,
                FOFX_ADDUNDORECORD,
                |operation| unsafe { operation.RenameItem(&item, PCWSTR(name.as_ptr()), None) },
            ))
        },
    )
    .await
}
