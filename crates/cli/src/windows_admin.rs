use anyhow::{Context as _, Result, ensure};
use std::{
    fs::{self, File},
    io::{self, Read as _},
    os::windows::fs::{MetadataExt as _, OpenOptionsExt as _},
    path::{Path, PathBuf},
    process::Command,
};
use windows::{
    Win32::{
        Storage::FileSystem::{FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT},
        System::Com::{
            CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
            CoUninitialize,
        },
        UI::{
            Shell::{
                FOFX_SHOWELEVATIONPROMPT, FileOperation, IFileOperation, IShellItem,
                SHCreateItemFromParsingName,
            },
            WindowsAndMessaging::{IDYES, MB_DEFBUTTON2, MB_ICONQUESTION, MB_YESNO, MessageBoxW},
        },
    },
    core::HSTRING,
};

fn needs_access(path: &Path) -> bool {
    if validate_file(path).is_err() {
        return false;
    }
    // Probe the caller's ACL permissions without creating or truncating a file.
    // A sharing violation (for example, an exclusive lock) is not an access denial.
    File::options()
        .read(true)
        .write(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
        .open(path)
        .is_err_and(|error| error.kind() == io::ErrorKind::PermissionDenied)
}

pub fn request_access(path: &Path) -> Result<bool> {
    if !needs_access(path) {
        return Ok(false);
    }
    let prompt = HSTRING::from(format!(
        "Zed needs permission to read or write {}.\n\nEdit a working copy? Save and close the tab to apply changes. Windows may ask for administrator approval.",
        path.display()
    ));
    let answer = unsafe {
        MessageBoxW(
            None,
            &prompt,
            &HSTRING::from("Zed — Protected file"),
            MB_YESNO | MB_DEFBUTTON2 | MB_ICONQUESTION,
        )
    };
    ensure!(answer == IDYES, "cancelled opening {path:?}");
    Ok(true)
}

pub fn edit(paths: Vec<PathBuf>) -> Result<()> {
    let [file] = paths.as_slice() else {
        anyhow::bail!("use zed --admin with one existing local file");
    };
    let path = std::path::absolute(file)?;
    validate_file(&path)?;
    let original = tempfile::tempdir()?;
    let working = tempfile::Builder::new().prefix("zed-edit-").tempdir()?;
    let name = path.file_name().context("missing file name")?;
    let snapshot = original.path().join(name);
    let copy = working.path().join(name);
    match fs::copy(&path, &snapshot) {
        Ok(_) => {}
        Err(error) if error.kind() == io::ErrorKind::PermissionDenied => {
            shell_copy(&path, original.path())?
        }
        Err(error) => return Err(error.into()),
    }
    // Create a writable file even if the source has the read-only attribute.
    io::copy(&mut File::open(&snapshot)?, &mut File::create_new(&copy)?)?;
    eprintln!(
        "Save and close the tab to apply changes to {}",
        path.display()
    );
    let status = Command::new(std::env::current_exe()?)
        .args(["--wait", "--"])
        .arg(&copy)
        .status()?;
    let result = (|| {
        ensure!(status.success(), "Zed exited with {status}");
        if needs_save(&path, &snapshot, &copy)? {
            shell_copy(&copy, path.parent().context("missing destination folder")?)?;
            ensure!(
                matches_original(&copy, &path)?,
                "Windows did not apply the changes"
            );
        }
        Ok::<_, anyhow::Error>(())
    })();
    if result.is_err() {
        let recovery = working.keep().join(name);
        eprintln!("Your working copy is at {}", recovery.display());
    }
    result
}

fn validate_file(path: &Path) -> Result<()> {
    let metadata = path.symlink_metadata()?;
    ensure!(
        metadata.is_file() && metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0,
        "expected a regular file, got {}",
        path.display()
    );
    Ok(())
}

fn needs_save(path: &Path, snapshot: &Path, copy: &Path) -> Result<bool> {
    validate_file(copy)?;
    if same_contents(snapshot, copy)? {
        return Ok(false);
    }
    validate_file(path)?;
    ensure!(
        matches_original(snapshot, path)?,
        "the original file changed while it was open"
    );
    Ok(true)
}

fn matches_original(local: &Path, original: &Path) -> Result<bool> {
    match same_contents(local, original) {
        Err(error) if error.kind() == io::ErrorKind::PermissionDenied => {
            let check = tempfile::tempdir()?;
            shell_copy(original, check.path())?;
            let name = original.file_name().context("missing file name")?;
            Ok(same_contents(local, &check.path().join(name))?)
        }
        result => Ok(result?),
    }
}

fn same_contents(left: &Path, right: &Path) -> io::Result<bool> {
    let mut left = File::open(left)?;
    let mut right = File::open(right)?;
    if left.metadata()?.len() != right.metadata()?.len() {
        return Ok(false);
    }
    let mut a = [0; 16384];
    let mut b = [0; 16384];
    loop {
        let count = left.read(&mut a)?;
        if count == 0 {
            return Ok(right.read(&mut b)? == 0);
        }
        right.read_exact(&mut b[..count])?;
        if a[..count] != b[..count] {
            return Ok(false);
        }
    }
}

// Let Explorer request approval for this one copy. An elevated Zed instance
// would also give its extensions and integrated terminals administrator rights.
fn shell_copy(source: &Path, folder: &Path) -> Result<()> {
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
        let result = (|| {
            let operation: IFileOperation =
                CoCreateInstance(&FileOperation, None, CLSCTX_INPROC_SERVER)?;
            let source: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(source), None)?;
            let folder: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(folder), None)?;
            operation.SetOperationFlags(FOFX_SHOWELEVATIONPROMPT)?;
            operation.CopyItem(&source, &folder, None, None)?;
            operation.PerformOperations()?;
            ensure!(
                !operation.GetAnyOperationsAborted()?.as_bool(),
                "Windows file copy cancelled"
            );
            Ok(())
        })();
        CoUninitialize();
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_read_only_files_without_changing_contents() -> Result<()> {
        let directory = tempfile::tempdir()?;
        let path = directory.path().join("file.txt");
        assert!(!needs_access(&path));
        assert!(!needs_access(directory.path()));
        fs::write(&path, "original")?;
        assert!(!needs_access(&path));
        let original = path.metadata()?.permissions();
        let mut read_only = original.clone();
        read_only.set_readonly(true);
        fs::set_permissions(&path, read_only)?;
        let denied = needs_access(&path);
        fs::set_permissions(&path, original)?;
        assert!(denied);
        assert_eq!(fs::read(&path)?, b"original");
        Ok(())
    }

    #[test]
    fn shell_copies_a_file_with_spaces_to_the_requested_folder() -> Result<()> {
        let source = tempfile::tempdir()?;
        let destination = tempfile::tempdir()?;
        let path = source.path().join("file with spaces.txt");
        fs::write(&path, "updated")?;
        shell_copy(&path, destination.path())?;
        assert_eq!(
            fs::read(destination.path().join("file with spaces.txt"))?,
            b"updated"
        );
        Ok(())
    }

    #[test]
    fn protects_external_changes_and_skips_unmodified_copies() -> Result<()> {
        let directory = tempfile::tempdir()?;
        let path = directory.path().join("protected file.txt");
        let snapshot = directory.path().join("snapshot");
        let copy = directory.path().join("copy");
        for file in [&path, &snapshot, &copy] {
            fs::write(file, "old")?;
        }
        assert!(!needs_save(&path, &snapshot, &copy)?);
        fs::write(&copy, "new")?;
        assert!(needs_save(&path, &snapshot, &copy)?);
        fs::write(&path, "concurrent change")?;
        assert!(needs_save(&path, &snapshot, &copy).is_err());
        assert_eq!(fs::read_to_string(&path)?, "concurrent change");
        Ok(())
    }
}
