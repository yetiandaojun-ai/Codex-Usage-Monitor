//! Only launch a locally installed, Authenticode-verified Codex CLI.
use anyhow::{Context, Result, ensure};
use std::{
    ffi::OsString,
    fs::File,
    ops::Deref,
    os::windows::{ffi::OsStringExt, fs::OpenOptionsExt, io::AsRawHandle},
    path::{Component, Path, PathBuf, Prefix},
};
use windows::{
    Win32::{
        Foundation::{HANDLE, HWND, INVALID_HANDLE_VALUE},
        Security::{
            Cryptography::{CERT_NAME_ATTR_TYPE, CertGetNameStringW, szOID_ORGANIZATION_NAME},
            WinTrust::*,
        },
        Storage::FileSystem::*,
        System::Com::CoTaskMemFree,
        UI::Shell::{
            FOLDERID_LocalAppData, FOLDERID_Profile, FOLDERID_ProgramFiles, KF_FLAG_DONT_VERIFY,
            SHGetKnownFolderPath,
        },
    },
    core::{GUID, HSTRING, PCWSTR},
};

/// Keep this value alive through process creation. The file cannot be opened
/// for writing or deletion while the verified handle is held.
pub struct VerifiedCli {
    path: PathBuf,
    _exe: File,
    _directories: Vec<File>,
}

impl AsRef<Path> for VerifiedCli {
    fn as_ref(&self) -> &Path {
        &self.path
    }
}

impl Deref for VerifiedCli {
    type Target = Path;

    fn deref(&self) -> &Path {
        self.as_ref()
    }
}

pub fn official_cli() -> Result<VerifiedCli> {
    known_folder(&FOLDERID_LocalAppData)
        .and_then(|root| {
            let bin = root.join(r"Programs\OpenAI\Codex\bin");
            verify(bin.join("codex.exe")).or_else(|_| standalone(&bin))
        })
        .or_else(|_| {
            verify(known_folder(&FOLDERID_ProgramFiles)?.join(r"OpenAI\Codex\bin\codex.exe"))
        })
        .context("未找到通过本机签名验证的官方 Codex 客户端")
}

fn known_folder(id: &GUID) -> Result<PathBuf> {
    // Resolve OS installation roots without probing redirected paths or consulting PATH.
    unsafe {
        let ptr = SHGetKnownFolderPath(id, KF_FLAG_DONT_VERIFY, None)?;
        let root = OsString::from_wide(ptr.as_wide());
        CoTaskMemFree(Some(ptr.0.cast()));
        Ok(root.into())
    }
}

fn local_path(path: &Path) -> bool {
    let mut parts = path.components();
    let Some(Component::Prefix(prefix)) = parts.next() else {
        return false;
    };
    let Prefix::Disk(letter) = prefix.kind() else {
        return false;
    };
    if parts.next() != Some(Component::RootDir)
        || !parts.all(
            |part| matches!(part, Component::Normal(s) if !s.as_encoded_bytes().contains(&b':')),
        )
    {
        return false;
    }
    const DRIVE_FIXED: u32 = 3;
    let root = [letter as u16, b':' as u16, b'\\' as u16, 0];
    unsafe { GetDriveTypeW(PCWSTR(root.as_ptr())) == DRIVE_FIXED }
}

// The official standalone installer uses exactly two junctions. Read their
// targets as data, never open or launch a file through either junction.
fn standalone(bin: &Path) -> Result<VerifiedCli> {
    let base = known_folder(&FOLDERID_Profile)?.join(r".codex\packages\standalone");
    ensure!(
        read_junction(bin)?.as_os_str() == base.join(r"current\bin").as_os_str(),
        "安装目录联接不匹配"
    );
    let release = read_junction(&base.join("current"))?;
    ensure!(expected_release(&base, &release), "版本目录联接不匹配");
    verify(release.join(r"bin\codex.exe"))
}

fn expected_release(base: &Path, target: &Path) -> bool {
    let Some(name) = target.file_name().and_then(|n| n.to_str()) else {
        return false;
    };
    let Some(version) = name
        .strip_suffix("-x86_64-pc-windows-msvc")
        .or_else(|| name.strip_suffix("-aarch64-pc-windows-msvc"))
    else {
        return false;
    };
    let mut parts = version.split('.');
    (0..3).all(|_| {
        parts
            .next()
            .is_some_and(|s| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit()))
    }) && parts.next().is_none()
        && target.as_os_str() == base.join("releases").join(name).as_os_str()
}

fn read_junction(path: &Path) -> Result<PathBuf> {
    const IO_REPARSE_TAG_MOUNT_POINT: u32 = 0xa0000003;
    let _parents = pin_parents(path)?;
    let dir = open_directory(path)?;
    let mut info = FILE_ATTRIBUTE_TAG_INFO::default();
    unsafe {
        GetFileInformationByHandleEx(
            HANDLE(dir.as_raw_handle()),
            FileAttributeTagInfo,
            (&raw mut info).cast(),
            size_of::<FILE_ATTRIBUTE_TAG_INFO>() as u32,
        )?;
    }
    ensure!(
        info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY.0 != 0
            && info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT.0 != 0
            && info.ReparseTag == IO_REPARSE_TAG_MOUNT_POINT,
        "不是安装目录联接"
    );
    Ok(std::fs::read_link(path)?)
}

fn open_directory(path: &Path) -> std::io::Result<File> {
    File::options()
        .access_mode((FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY).0)
        .share_mode((FILE_SHARE_READ | FILE_SHARE_WRITE).0)
        .custom_flags((FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT).0)
        .open(path)
}

fn pin_parents(path: &Path) -> Result<Vec<File>> {
    ensure!(local_path(path), "安装路径不是本地固定磁盘");
    // Check each component before descending. Deny directory renames while
    // allowing other applications to continue reading and writing their files.
    let mut directories = Vec::new();
    for parent in path
        .ancestors()
        .skip(1)
        .collect::<Vec<_>>()
        .into_iter()
        .rev()
    {
        let dir = open_directory(parent)?;
        check_handle(&dir, true)?;
        directories.push(dir);
    }
    Ok(directories)
}

fn verify(path: PathBuf) -> Result<VerifiedCli> {
    let directories = pin_parents(&path)?;
    let exe = File::options()
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(&path)?;
    check_handle(&exe, false)?;
    let handle = HANDLE(exe.as_raw_handle());
    let name = HSTRING::from(path.as_path());
    let mut resolved = vec![0u16; name.len() + 5];
    let len =
        unsafe { GetFinalPathNameByHandleW(handle, &mut resolved, FILE_NAME_NORMALIZED) } as usize;
    ensure!(
        len == name.len() + 4
            && resolved[..4].iter().copied().eq(r"\\?\".encode_utf16())
            && OsString::from_wide(&resolved[4..len]).eq_ignore_ascii_case(path.as_os_str()),
        "安装路径发生重定向"
    );
    ensure!(signed_by_openai(&name, &exe), "Codex 签名未通过验证");
    Ok(VerifiedCli {
        path,
        _exe: exe,
        _directories: directories,
    })
}

fn check_handle(file: &File, directory: bool) -> Result<()> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut info)? };
    ensure!(
        info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0
            && (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY.0 != 0) == directory
            && (directory || info.nNumberOfLinks == 1),
        "安装路径含链接或类型异常"
    );
    Ok(())
}

fn signed_by_openai(name: &HSTRING, exe: &File) -> bool {
    let mut file = WINTRUST_FILE_INFO {
        cbStruct: size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: PCWSTR(name.as_ptr()),
        hFile: HANDLE(exe.as_raw_handle()),
        ..Default::default()
    };
    let mut data = WINTRUST_DATA {
        cbStruct: size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: WTD_REVOKE_NONE,
        dwUnionChoice: WTD_CHOICE_FILE,
        Anonymous: WINTRUST_DATA_0 { pFile: &mut file },
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE | WTD_DISABLE_MD2_MD4,
        ..Default::default()
    };
    let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    let hwnd = HWND(INVALID_HANDLE_VALUE.0);
    // All backing storage outlives both calls. Close even on a failed VERIFY.
    unsafe {
        let status = WinVerifyTrust(hwnd, &mut action, (&raw mut data).cast());
        let valid =
            status == 0 && !data.hWVTStateData.is_invalid() && openai_signer(data.hWVTStateData);
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(hwnd, &mut action, (&raw mut data).cast());
        valid
    }
}

// SAFETY: state must belong to a successful, still-open WinVerifyTrust verification.
unsafe fn openai_signer(state: HANDLE) -> bool {
    // Use the verified signer, never the timestamp countersigner or an
    // unrelated certificate bundled with the executable.
    unsafe {
        let provider = WTHelperProvDataFromStateData(state);
        if provider.is_null() {
            return false;
        }
        let signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if signer.is_null() || (*signer).dwError != 0 || (*signer).csCertChain == 0 {
            return false;
        }
        let leaf = WTHelperGetProvCertFromChain(signer, 0);
        if leaf.is_null() || (*leaf).pCert.is_null() || (*leaf).dwError != 0 {
            return false;
        }
        let mut org = [0u16; 128];
        let len = CertGetNameStringW(
            (*leaf).pCert,
            CERT_NAME_ATTR_TYPE,
            0,
            Some(szOID_ORGANIZATION_NAME.as_ptr().cast()),
            Some(&mut org),
        ) as usize;
        (2..org.len()).contains(&len) && allowed_organization(&org[..len - 1])
    }
}

fn allowed_organization(org: &[u16]) -> bool {
    ["OpenAI OpCo, LLC", "OpenAI, L.L.C."]
        .iter()
        .any(|name| name.encode_utf16().eq(org.iter().copied()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_fixed_standalone_release_layout() {
        let base = Path::new(r"C:\user\.codex\packages\standalone");
        let valid = |suffix: &str| expected_release(base, &base.join(suffix));
        assert!(valid(r"releases\0.153.4-x86_64-pc-windows-msvc"));
        assert!(!valid(r"releases\evil-x86_64-pc-windows-msvc"));
        assert!(!valid(r"releases\sub\0.153.4-x86_64-pc-windows-msvc"));
        assert!(!valid(r"releases\..\0.153.4-x86_64-pc-windows-msvc"));
        assert!(!valid(r"other\0.153.4-x86_64-pc-windows-msvc"));
    }

    #[test]
    fn exact_organization_only() {
        let allowed = |s: &str| allowed_organization(&s.encode_utf16().collect::<Vec<_>>());
        assert!(allowed("OpenAI OpCo, LLC"));
        assert!(allowed("OpenAI, L.L.C."));
        assert!(!allowed("OpenAI"));
        assert!(!allowed("OpenAI OpCo, LLC test"));
        assert!(!allowed("OpenAI OpCo, LLC\0test"));
    }

    #[test]
    fn rejects_nonlocal_and_ambiguous_paths() {
        for path in [
            r"codex.exe",
            r"C:codex.exe",
            r"\\server\share\codex.exe",
            r"\\?\C:\codex.exe",
            r"C:\test\..\codex.exe",
            r"C:\codex.exe:stream",
        ] {
            assert!(!local_path(Path::new(path)));
        }
    }

    #[test]
    #[ignore = "requires an installed official Codex CLI; verifies without launching"]
    fn installed_signature() -> Result<()> {
        let cli = official_cli()?;
        assert_eq!(cli.file_name().unwrap(), "codex.exe");
        Ok(())
    }
}
