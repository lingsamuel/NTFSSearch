use base64::{engine::general_purpose::STANDARD, Engine};
use std::{mem::size_of, ptr};
use windows::{
    core::{Owned, PCWSTR, PWSTR},
    Win32::{
        Graphics::{
            Gdi::{GetObjectType, OBJ_BITMAP},
            Imaging::{
                CLSID_WICImagingFactory, GUID_WICPixelFormat32bppRGBA, IWICBitmapSource,
                IWICImagingFactory, WICBitmapInterpolationModeFant, WICBitmapUsePremultipliedAlpha,
                WICConvertBitmapSource,
            },
        },
        System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER},
        UI::{
            Shell::{ExtractIconExW, PathParseIconLocationW},
            WindowsAndMessaging::{
                GetMenuItemInfoW, HICON, HMENU, MENUITEMINFOW, MFT_OWNERDRAW, MIIM_BITMAP,
                MIIM_FTYPE,
            },
        },
    },
};

/// 只解析系统返回的默认应用图标位置，支持 EXE、DLL 和 ICO 的标准索引。
pub(crate) fn application_icon(reference: &str) -> Option<String> {
    let mut path: Vec<_> = reference.encode_utf16().chain([0]).collect();
    let factory = imaging_factory()?;
    unsafe {
        let index = PathParseIconLocationW(PWSTR(path.as_mut_ptr()));
        let mut icon = HICON::default();
        if ExtractIconExW(PCWSTR(path.as_ptr()), index, None, Some(&mut icon), 1) != 1 {
            return None;
        }
        let icon = Owned::new(icon);
        let bitmap = factory.CreateBitmapFromHICON(*icon).ok()?;
        encode(&factory, &bitmap)
    }
}

/// 在持有原生菜单的 STA 上按命令号读取。位图属于菜单，读取期间借用，绝不销毁。
pub(crate) fn command_icons(
    menu: HMENU,
    first: u32,
    offsets: impl Iterator<Item = u32>,
) -> Vec<(u32, String)> {
    let Some(factory) = imaging_factory() else {
        return Vec::new();
    };
    offsets
        .filter_map(|offset| {
            let mut item = MENUITEMINFOW {
                cbSize: size_of::<MENUITEMINFOW>() as u32,
                fMask: MIIM_BITMAP | MIIM_FTYPE,
                ..Default::default()
            };
            unsafe {
                GetMenuItemInfoW(menu, first + offset, false, &mut item).ok()?;
                // 回调和系统内置图形也占用 hbmpItem 字段，但并不是可读取的位图句柄。
                if item.fType.0 & MFT_OWNERDRAW.0 != 0
                    || item.hbmpItem.is_invalid()
                    || GetObjectType(item.hbmpItem.into()) != OBJ_BITMAP.0 as u32
                {
                    return None;
                }
                let bitmap = factory
                    .CreateBitmapFromHBITMAP(
                        item.hbmpItem,
                        Default::default(),
                        WICBitmapUsePremultipliedAlpha,
                    )
                    .ok()?;
                Some((offset, encode(&factory, &bitmap)?))
            }
        })
        .collect()
}

fn imaging_factory() -> Option<IWICImagingFactory> {
    unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }.ok()
}

// WIC 统一处理图标蒙版、通道顺序和预乘透明度。为高 DPI 保留最多两倍显示尺寸。
fn encode(factory: &IWICImagingFactory, source: &IWICBitmapSource) -> Option<String> {
    let (mut width, mut height) = (0, 0);
    let pixels = unsafe {
        source.GetSize(&mut width, &mut height).ok()?;
        let max = width.max(height);
        let scaler;
        let source = if max > 32 {
            width = ((width as u64 * 32 / max as u64) as u32).max(1);
            height = ((height as u64 * 32 / max as u64) as u32).max(1);
            scaler = factory.CreateBitmapScaler().ok()?;
            scaler
                .Initialize(source, width, height, WICBitmapInterpolationModeFant)
                .ok()?;
            &*scaler
        } else {
            source
        };
        let rgba = WICConvertBitmapSource(&GUID_WICPixelFormat32bppRGBA, source).ok()?;
        let mut pixels = vec![0; (width * height * 4) as usize];
        rgba.CopyPixels(ptr::null(), width * 4, &mut pixels).ok()?;
        pixels
    };
    let mut bytes = Vec::new();
    let mut encoder = png::Encoder::new(&mut bytes, width, height);
    encoder.set_color(png::ColorType::Rgba);
    let mut writer = encoder.write_header().ok()?;
    writer.write_image_data(&pixels).ok()?;
    writer.finish().ok()?;
    Some(format!("data:image/png;base64,{}", STANDARD.encode(bytes)))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::shell_files::OleApartment;
    use windows::{
        core::w,
        Win32::{
            Graphics::Gdi::CreateBitmap,
            UI::WindowsAndMessaging::{
                AppendMenuW, CreatePopupMenu, SetMenuItemInfoW, HBMMENU_CALLBACK, MF_STRING,
            },
        },
    };

    #[test]
    fn reads_real_bitmaps_by_command_without_taking_ownership() -> windows::core::Result<()> {
        let _ole = OleApartment::enter()?;
        unsafe {
            let pixels = [0xff3366ccu32; 16 * 16];
            let bitmap = Owned::new(CreateBitmap(16, 16, 1, 32, Some(pixels.as_ptr().cast())));
            let menu = Owned::new(CreatePopupMenu()?);
            for (id, image) in [
                (3, HBMMENU_CALLBACK),
                (9, *bitmap),
                (11, Default::default()),
            ] {
                AppendMenuW(*menu, MF_STRING, id, w!("操作"))?;
                SetMenuItemInfoW(
                    *menu,
                    id as u32,
                    false,
                    &MENUITEMINFOW {
                        cbSize: size_of::<MENUITEMINFOW>() as u32,
                        fMask: MIIM_BITMAP,
                        hbmpItem: image,
                        ..Default::default()
                    },
                )?;
            }
            let icons = command_icons(*menu, 1, [2, 8, 10].into_iter());
            assert_eq!(icons.len(), 1);
            assert_eq!(icons[0].0, 8);
            assert_eq!(GetObjectType((*bitmap).into()), OBJ_BITMAP.0 as u32);
            let bytes = STANDARD
                .decode(icons[0].1.split_once(',').unwrap().1)
                .unwrap();
            let mut reader = png::Decoder::new(std::io::Cursor::new(bytes))
                .read_info()
                .unwrap();
            let mut rgba = vec![0; reader.output_buffer_size().unwrap()];
            let frame = reader.next_frame(&mut rgba).unwrap();
            assert_eq!((frame.width, frame.height), (16, 16));
            assert_eq!(&rgba[..4], &[0x33, 0x66, 0xcc, 255]);
        }
        Ok(())
    }
}
