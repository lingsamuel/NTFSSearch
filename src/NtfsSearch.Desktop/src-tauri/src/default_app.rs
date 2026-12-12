use crate::shell_files::{decode_path, OleApartment};
use std::os::windows::ffi::OsStrExt;
use windows::{
    core::{PCWSTR, PWSTR},
    Win32::UI::Shell::{
        AssocQueryStringW, PathFindExtensionW, ASSOCF_NONE, ASSOCSTR, ASSOCSTR_FRIENDLYAPPNAME,
        ASSOCSTR_PROGID,
    },
};

/// 只在打开文件菜单时读取当前用户的默认关联。实际打开仍由 Windows 自行解析。
#[tauri::command]
pub(crate) async fn default_app_name(key: String) -> Option<String> {
    tauri::async_runtime::spawn_blocking(move || {
        let path = decode_path(&key).ok()?;
        let name: Vec<_> = path.file_name()?.encode_wide().chain([0]).collect();
        let _ole = OleApartment::enter().ok()?;
        let extension = unsafe { PathFindExtensionW(PCWSTR(name.as_ptr())) };
        if extension.is_null() || unsafe { extension.is_empty() } {
            return None;
        }
        let extension = PCWSTR(extension.as_ptr());
        // 未关联的后缀也可能成功返回本地化的“选取应用”。按 ProgID 识别系统占位项。
        let id = association(extension, ASSOCSTR_PROGID)?;
        if id.eq_ignore_ascii_case("Unknown")
            || id.eq_ignore_ascii_case("Applications\\OpenWith.exe")
        {
            return None;
        }
        association(extension, ASSOCSTR_FRIENDLYAPPNAME)
    })
    .await
    .ok()
    .flatten()
}

fn association(extension: PCWSTR, field: ASSOCSTR) -> Option<String> {
    let mut length = 0;
    unsafe {
        AssocQueryStringW(ASSOCF_NONE, field, extension, None, None, &mut length)
            .ok()
            .ok()?;
        let mut buffer = vec![0u16; length as usize];
        AssocQueryStringW(
            ASSOCF_NONE,
            field,
            extension,
            None,
            Some(PWSTR(buffer.as_mut_ptr())),
            &mut length,
        )
        .ok()
        .ok()?;
        let value = String::from_utf16_lossy(buffer.split(|unit| *unit == 0).next()?);
        (!value.trim().is_empty()).then_some(value)
    }
}
