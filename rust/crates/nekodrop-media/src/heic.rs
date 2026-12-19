// SPDX-License-Identifier: GPL-2.0-only
//! Windows WIC HEIC -> JPEG decoding, EXIF orientation normalization,
//! and PR #512 atomic non-overwriting `save_converted_jpeg`.

use crate::MediaError;
use image::codecs::jpeg::JpegEncoder;
use image::{ColorType, ImageEncoder, RgbaImage};
use nekodrop_transfer::media::MediaTypes;
use std::fs::{self, File, OpenOptions};
use std::io::{self, BufWriter, Write};
use std::path::{Path, PathBuf};
use uuid::Uuid;

/// Applies EXIF orientation (`1..=8`) to an RGBA image.
pub fn apply_exif_orientation(img: RgbaImage, orientation: u16) -> RgbaImage {
    match orientation {
        2 => image::imageops::flip_horizontal(&img),
        3 => image::imageops::rotate180(&img),
        4 => image::imageops::flip_vertical(&img),
        5 => image::imageops::flip_horizontal(&image::imageops::rotate90(&img)),
        6 => image::imageops::rotate90(&img),
        7 => image::imageops::flip_horizontal(&image::imageops::rotate270(&img)),
        8 => image::imageops::rotate270(&img),
        _ => img,
    }
}

/// Converts a `.heic` / `.heif` photo into a sibling `.jpg` copy using Windows WIC
/// (requires Microsoft's HEIF Image Extensions on Windows 10/11).
pub fn try_convert_heic_to_jpg(source_path: &Path) -> Result<PathBuf, MediaError> {
    if !source_path.is_file() || !MediaTypes::is_heic(source_path) {
        return Err(MediaError::Codec("not an existing HEIC/HEIF file".into()));
    }
    let dir = source_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let stem = source_path
        .file_stem()
        .and_then(|s| s.to_str())
        .filter(|s| !s.is_empty())
        .unwrap_or("image");

    let img = decode_image_with_wic_rgba(source_path)?;
    let rgb = image::DynamicImage::ImageRgba8(img).to_rgb8();
    let (w, h) = rgb.dimensions();

    save_converted_jpeg(dir, stem, |file| {
        let mut writer = BufWriter::new(file);
        let encoder = JpegEncoder::new_with_quality(&mut writer, 92);
        encoder
            .write_image(rgb.as_raw(), w, h, ColorType::Rgb8.into())
            .map_err(MediaError::Image)?;
        writer.flush().map_err(MediaError::Io)?;
        Ok(())
    })
}

/// Decodes any WIC-supported image (including `.heic`/`.heif` when HEIF extension is installed)
/// into an EXIF-oriented `RgbaImage`.
#[cfg(windows)]
pub fn decode_image_with_wic_rgba(path: &Path) -> Result<RgbaImage, MediaError> {
    use std::os::windows::ffi::OsStrExt;
    use windows::core::{PCWSTR, PROPVARIANT};
    use windows::Win32::Foundation::GENERIC_READ;
    use windows::Win32::Graphics::Imaging::{
        CLSID_WICImagingFactory, GUID_WICPixelFormat32bppRGBA, IWICImagingFactory,
        IWICMetadataQueryReader, WICBitmapDitherTypeNone, WICBitmapPaletteTypeCustom,
        WICDecodeMetadataCacheOnLoad,
    };
    use windows::Win32::System::Com::{
        CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_INPROC_SERVER,
        COINIT_MULTITHREADED,
    };

    struct ComGuard(bool);
    impl Drop for ComGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe { CoUninitialize() };
            }
        }
    }

    let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
    // S_OK (0) or S_FALSE (1) mean we must pair with CoUninitialize; RPC_E_CHANGED_MODE means STA is active.
    let com_guard = ComGuard(hr.is_ok());

    let factory: IWICImagingFactory =
        unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
            .map_err(|e| MediaError::Codec(format!("WIC factory failed: {e}")))?;

    let wide_path: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    let decoder = unsafe {
        factory.CreateDecoderFromFilename(
            PCWSTR(wide_path.as_ptr()),
            None,
            GENERIC_READ,
            WICDecodeMetadataCacheOnLoad,
        )
    }
    .map_err(|e| MediaError::Codec(format!("WIC decode failed: {e}")))?;

    let frame = unsafe { decoder.GetFrame(0) }
        .map_err(|e| MediaError::Codec(format!("WIC frame 0 missing: {e}")))?;

    let mut w = 0u32;
    let mut h = 0u32;
    unsafe { frame.GetSize(&mut w, &mut h) }
        .map_err(|e| MediaError::Codec(format!("WIC GetSize failed: {e}")))?;
    if w == 0 || h == 0 {
        return Err(MediaError::Codec("WIC image has zero dimensions".into()));
    }

    let orientation = unsafe {
        frame
            .GetMetadataQueryReader()
            .ok()
            .and_then(|qr| query_wic_orientation(&qr))
    }
    .or_else(|| crate::exif::read_orientation(path))
    .unwrap_or(1);

    unsafe fn query_wic_orientation(qr: &IWICMetadataQueryReader) -> Option<u16> {
        for query in [
            windows::core::w!("System.Photo.Orientation"),
            windows::core::w!("/app1/ifd/{ushort=274}"),
            windows::core::w!("/ifd/{ushort=274}"),
        ] {
            let mut pv = PROPVARIANT::default();
            if qr.GetMetadataByName(query, &mut pv).is_ok() {
                if let Ok(val) = u16::try_from(&pv) {
                    return Some(val);
                }
            }
        }
        None
    }

    let converter = unsafe { factory.CreateFormatConverter() }
        .map_err(|e| MediaError::Codec(format!("WIC converter failed: {e}")))?;
    unsafe {
        converter.Initialize(
            &frame,
            &GUID_WICPixelFormat32bppRGBA,
            WICBitmapDitherTypeNone,
            None,
            0.0,
            WICBitmapPaletteTypeCustom,
        )
    }
    .map_err(|e| MediaError::Codec(format!("WIC format convert failed: {e}")))?;

    let stride = w
        .checked_mul(4)
        .ok_or_else(|| MediaError::Codec("image stride overflow".into()))?;
    let buf_len = (stride as usize)
        .checked_mul(h as usize)
        .ok_or_else(|| MediaError::Codec("image buffer overflow".into()))?;
    let mut pixels = vec![0u8; buf_len];
    unsafe { converter.CopyPixels(std::ptr::null(), stride, &mut pixels) }
        .map_err(|e| MediaError::Codec(format!("WIC CopyPixels failed: {e}")))?;

    drop(com_guard);

    let raw = RgbaImage::from_raw(w, h, pixels)
        .ok_or_else(|| MediaError::Codec("invalid WIC RGBA buffer".into()))?;
    Ok(apply_exif_orientation(raw, orientation))
}

#[cfg(not(windows))]
pub fn decode_image_with_wic_rgba(_path: &Path) -> Result<RgbaImage, MediaError> {
    Err(MediaError::Unsupported("Windows WIC required for HEIC"))
}

/// PR #512: Atomically writes encoded JPEG bytes to `<dir>/<uuid>.tmp` (`create_new(true)`)
/// and claims the first unused name among `stem.jpg`, `stem (2).jpg`..`stem (999).jpg`,
/// `stem-<uuid>.jpg` using a non-overwriting OS rename (`ReplaceIfExists = false`).
/// Cleans up `.tmp` on any failure.
pub fn save_converted_jpeg<F>(dir: &Path, stem: &str, encode: F) -> Result<PathBuf, MediaError>
where
    F: FnOnce(&mut File) -> Result<(), MediaError>,
{
    fs::create_dir_all(dir)?;
    let tmp = dir.join(format!("{}.tmp", Uuid::new_v4().simple()));

    struct Cleanup<'a> {
        path: &'a Path,
        published: bool,
    }
    impl Drop for Cleanup<'_> {
        fn drop(&mut self) {
            if !self.published {
                let _ = fs::remove_file(self.path);
            }
        }
    }

    let mut guard = Cleanup {
        path: &tmp,
        published: false,
    };

    {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&tmp)?;
        encode(&mut file)?;
        file.flush()?;
    }

    for i in 1..=1000 {
        let name = if i == 1 {
            stem.to_string()
        } else if i < 1000 {
            format!("{stem} ({i})")
        } else {
            format!("{stem}-{}", Uuid::new_v4().simple())
        };
        let target = dir.join(format!("{name}.jpg"));
        if target.exists() {
            continue;
        }
        match rename_no_overwrite(&tmp, &target) {
            Ok(()) => {
                guard.published = true;
                return Ok(target);
            }
            Err(e) if is_already_exists(&e) || target.exists() => continue,
            Err(e) => return Err(MediaError::Io(e)),
        }
    }

    Err(MediaError::Io(io::Error::new(
        io::ErrorKind::AlreadyExists,
        "No available JPEG filename.",
    )))
}

fn is_already_exists(e: &io::Error) -> bool {
    if e.kind() == io::ErrorKind::AlreadyExists {
        return true;
    }
    #[cfg(windows)]
    {
        matches!(e.raw_os_error(), Some(80 | 183)) // ERROR_FILE_EXISTS | ERROR_ALREADY_EXISTS
    }
    #[cfg(not(windows))]
    {
        false
    }
}

#[cfg(windows)]
fn rename_no_overwrite(src: &Path, dst: &Path) -> io::Result<()> {
    use std::mem::offset_of;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        CreateFileW, FileRenameInfo, SetFileInformationByHandle, DELETE,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_RENAME_INFO, FILE_SHARE_DELETE, FILE_SHARE_READ,
        FILE_SHARE_WRITE, OPEN_EXISTING,
    };

    const SYNCHRONIZE: u32 = 0x0010_0000;

    let src_wide: Vec<u16> = src
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let dst_abs = fs::canonicalize(dst.parent().unwrap_or_else(|| Path::new(".")))
        .map(|p| p.join(dst.file_name().unwrap_or_default()))
        .unwrap_or_else(|_| dst.to_path_buf());
    // Strip verbatim \\?\ prefix if canonicalize added it only when dst didn't have one;
    // SetFileInformationByHandle accepts both, and canonicalize keeps it valid >260 chars too.
    let dst_wide: Vec<u16> = dst_abs.as_os_str().encode_wide().collect();
    let file_name_bytes = dst_wide
        .len()
        .checked_mul(2)
        .and_then(|n| u32::try_from(n).ok())
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "destination path too long"))?;

    let header_bytes = offset_of!(FILE_RENAME_INFO, FileName);
    let total_bytes = header_bytes + file_name_bytes as usize + 2; // +2 for trailing NUL
    let mut buf = vec![0u8; total_bytes];
    unsafe {
        let info = &mut *(buf.as_mut_ptr() as *mut FILE_RENAME_INFO);
        info.Anonymous.ReplaceIfExists = 0; // FALSE: atomic fail-if-exists
        info.RootDirectory = ptr::null_mut();
        info.FileNameLength = file_name_bytes;
        let name_dst = buf.as_mut_ptr().add(header_bytes) as *mut u16;
        ptr::copy_nonoverlapping(dst_wide.as_ptr(), name_dst, dst_wide.len());
    }

    unsafe {
        let handle = CreateFileW(
            src_wide.as_ptr(),
            DELETE | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            ptr::null(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            ptr::null_mut(),
        );
        if handle == INVALID_HANDLE_VALUE || handle.is_null() {
            return Err(io::Error::last_os_error());
        }
        let ok = SetFileInformationByHandle(
            handle,
            FileRenameInfo,
            buf.as_ptr().cast(),
            total_bytes as u32,
        );
        let err = if ok == 0 {
            Some(io::Error::last_os_error())
        } else {
            None
        };
        CloseHandle(handle);
        match err {
            Some(e) => Err(e),
            None => Ok(()),
        }
    }
}

#[cfg(not(windows))]
fn rename_no_overwrite(src: &Path, dst: &Path) -> io::Result<()> {
    fs::hard_link(src, dst)?;
    fs::remove_file(src)
}
