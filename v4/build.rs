//! Compile the native Windows application icon and version into the executable.
use std::{env, fs, path::PathBuf, process::Command};
fn icon(size: u32) -> Vec<u8> {
    let mut v = vec![0; 40 + (size * size * 4 + size * size.div_ceil(32) * 4) as usize];
    for (off, val) in [(0, 40u32), (4, size), (8, size * 2), (12, (32 << 16) | 1)] {
        v[off..off + 4].copy_from_slice(&val.to_le_bytes());
    }
    for y in 0..size {
        for x in 0..size {
            let mut alpha = 0u32;
            let mut light = 0u32;
            for j in 0..4 {
                for i in 0..4 {
                    let a = (x as f32 + (i as f32 + 0.5) * 0.25) * 32. / size as f32;
                    let b = (y as f32 + (j as f32 + 0.5) * 0.25) * 32. / size as f32;
                    if (a - a.clamp(8., 24.)).powi(2) + (b - b.clamp(8., 24.)).powi(2) > 60. {
                        continue;
                    }
                    alpha += 1;
                    for (sx, sy, dx, dy) in
                        [(6., 22., 7., -7.), (13., 15., 4., 4.), (17., 19., 9., -9.)]
                    {
                        let t =
                            (((a - sx) * dx + (b - sy) * dy) / (dx * dx + dy * dy)).clamp(0., 1.);
                        if (a - sx - dx * t).powi(2) + (b - sy - dy * t).powi(2) < 2.45 {
                            light += 1;
                            break;
                        }
                    }
                }
            }
            let index = ((size - 1 - y) * size + x) as usize;
            let blend = |value: u32| ((value * (alpha - light) + 255 * light) / alpha.max(1)) as u8;
            v[40 + 4 * index..44 + 4 * index].copy_from_slice(&[
                blend(118),
                blend(127),
                blend(16),
                (alpha * 255 / 16) as u8,
            ]);
            if alpha == 0 {
                v[40 + (size * size * 4 + (size - 1 - y) * size.div_ceil(32) * 4 + x / 8)
                    as usize] |= 128 >> (x % 8);
            }
        }
    }
    v
}
fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    if env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") {
        return;
    }
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    let sizes = [16u32, 24, 32, 48, 64, 128];
    let mut ico = vec![0, 0, 1, 0, sizes.len() as u8, 0];
    let mut body = Vec::new();
    for n in sizes {
        let bytes = icon(n);
        let off = (6 + 16 * sizes.len() + body.len()) as u32;
        ico.extend([n as u8, n as u8, 0, 0, 1, 0, 32, 0]);
        ico.extend((bytes.len() as u32).to_le_bytes());
        ico.extend(off.to_le_bytes());
        body.extend(bytes);
    }
    ico.extend(body);
    fs::write(out.join("usage.ico"), ico).unwrap();
    fs::write(
        out.join("usage.rc"),
        r#"1 ICON "usage.ico"
1 VERSIONINFO
FILEVERSION 4,0,0,6
PRODUCTVERSION 4,0,0,6
FILETYPE 1
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "040904B0"
  BEGIN
   VALUE "FileDescription", "Codex Usage Monitor"
   VALUE "FileVersion", "4.0.0-beta.2.1"
   VALUE "ProductName", "Codex Usage Monitor"
   VALUE "ProductVersion", "4.0.0-beta.2.1"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x0409, 1200
 END
END"#,
    )
    .unwrap();
    let sdk = PathBuf::from(env::var_os("ProgramFiles(x86)").unwrap_or_default())
        .join("Windows Kits/10/bin");
    let rc = fs::read_dir(sdk)
        .into_iter()
        .flatten()
        .flatten()
        .map(|e| e.path().join("x64/rc.exe"))
        .filter(|p| p.is_file())
        .max();
    if let Some(rc) = rc {
        let ok = Command::new(rc)
            .current_dir(&out)
            .args(["/nologo", "/fo", "usage.res", "usage.rc"])
            .status()
            .unwrap();
        assert!(ok.success(), "Windows resource compilation failed");
        println!(
            "cargo:rustc-link-arg-bin=codex-usage={}",
            out.join("usage.res").display()
        );
    } else {
        println!("cargo:warning=Windows SDK not detected, skipping version resource");
    }
}
