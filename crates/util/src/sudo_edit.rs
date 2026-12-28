use anyhow::{Context as _, Result, ensure};
use nix::{
    errno::Errno,
    unistd::{AccessFlags, Uid, User, access, geteuid, initgroups, setgid, setuid},
};
use std::{
    ffi::CString,
    fs::OpenOptions,
    io::{self, BufRead, BufReader, Write},
    os::unix::fs::PermissionsExt as _,
    path::{Path, PathBuf},
    process::Command,
};

pub fn invoked_by_sudo() -> bool {
    geteuid().is_root() && std::env::var_os("SUDO_UID").is_some()
}

fn needs_access(path: &Path) -> bool {
    match path.symlink_metadata() {
        Ok(metadata) if metadata.is_file() => {
            matches!(
                access(path, AccessFlags::R_OK | AccessFlags::W_OK),
                Err(Errno::EACCES | Errno::EPERM)
            )
        }
        // A non-searchable parent can prevent even stat. sudoedit will check
        // the path again with its own policy before opening anything.
        Err(error) => error.kind() == io::ErrorKind::PermissionDenied,
        _ => false,
    }
}

/// Only a positive response from the controlling terminal may start sudoedit.
/// Never consume piped input, even when sudo has cached credentials.
pub fn request_access(path: &Path) -> Result<bool> {
    if !needs_access(path) {
        return Ok(false);
    }
    let Ok(mut terminal) = OpenOptions::new().read(true).write(true).open("/dev/tty") else {
        eprintln!(
            "No terminal to request access to {path:?}. Use zed --admin from an interactive terminal."
        );
        return Ok(false);
    };
    write!(
        terminal,
        "Zed needs permission to read or write {path:?}. Edit with sudoedit? [y/N] "
    )?;
    terminal.flush()?;
    let mut answer = String::new();
    BufReader::new(terminal).read_line(&mut answer)?;
    ensure!(
        matches!(answer.trim().to_ascii_lowercase().as_str(), "y" | "yes"),
        "cancelled opening {path:?}"
    );
    Ok(true)
}

/// Run the system's sudoedit protocol. Neither the editor nor its IPC connection
/// should ever inherit the permissions of the outer sudo invocation.
pub fn edit(paths: Vec<PathBuf>, remote_socket: Option<&Path>) -> Result<()> {
    ensure!(
        !paths.is_empty() && paths.len() <= 64,
        "provide 1 to 64 file paths"
    );
    let mut sudo = Command::new("/usr/bin/sudo");
    if geteuid().is_root() {
        let uid = Uid::from_raw(
            std::env::var("SUDO_UID")
                .context("use sudo as a regular user")?
                .parse()?,
        );
        ensure!(!uid.is_root(), "sudoedit requires a non-root calling user");
        let user = User::from_uid(uid)?.context("unknown sudo user")?;
        initgroups(&CString::new(user.name.as_str())?, user.gid)?;
        setgid(user.gid)?;
        setuid(uid)?;
        ensure!(geteuid() == uid, "failed to drop root privileges");
        sudo.env("HOME", user.dir)
            .env("USER", &user.name)
            .env("LOGNAME", &user.name)
            .env("XDG_RUNTIME_DIR", format!("/run/user/{uid}"))
            .env_remove("SUDO_UID")
            .env_remove("SUDO_GID")
            .env_remove("SUDO_USER")
            .env_remove("SUDO_COMMAND");
    }
    if let Some(socket) = remote_socket {
        sudo.env("ZED_REMOTE_CLI_SOCKET", socket);
    }
    // sudo splits SUDO_EDITOR on whitespace. A private symlink also preserves
    // argv[0] = zed for the remote server's terminal entry point.
    let directory = tempfile::Builder::new()
        .prefix("zed-edit-")
        .permissions(std::fs::Permissions::from_mode(0o700))
        .tempdir_in("/tmp")?;
    let editor = directory.path().join("zed");
    std::os::unix::fs::symlink(std::env::current_exe()?, &editor)?;
    sudo.env("SUDO_EDITOR", format!("{} --wait", editor.display()))
        .args(["--edit", "--"]);
    for path in paths {
        ensure!(
            !path.as_os_str().is_empty() && path != Path::new("-"),
            "expected a file path"
        );
        let path = std::path::absolute(path)?;
        if let Ok(metadata) = path.symlink_metadata() {
            ensure!(
                metadata.is_file(),
                "{} is not a regular file",
                path.display()
            );
        }
        sudo.arg(path);
    }
    eprintln!("Save and close the file tab in Zed to finish sudoedit.");
    let status = sudo.status().context("starting /usr/bin/sudo --edit")?;
    ensure!(status.success(), "sudoedit did not complete ({status})");
    Ok(())
}
