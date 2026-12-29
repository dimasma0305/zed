use crate::HeadlessProject;
use anyhow::{Context as _, Result};
use clap::Parser;
use futures::{AsyncReadExt as _, AsyncWriteExt as _, FutureExt as _};
use gpui::{Context, Task};
use net::async_net::{UnixListener, UnixStream};
use std::{
    io::{Read, Write},
    path::{Path, PathBuf},
    time::Duration,
};
use tempfile::TempDir;
use util::ResultExt as _;

const MAX_MESSAGE_BYTES: usize = 64 * 1024;
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);

#[derive(Parser)]
#[command(
    name = "zed",
    about = "Open files or folders in this Zed window. With no path, open the current folder."
)]
struct Args {
    /// Add folders to the connected project instead of opening a separate project.
    #[arg(short, long)]
    add: bool,
    /// Wait until the opened file tabs are closed.
    #[arg(short, long, conflicts_with = "add")]
    wait: bool,
    /// Edit protected files via sudoedit, applying changes when the tabs close.
    #[cfg(target_os = "linux")]
    #[arg(long, conflicts_with = "add")]
    admin: bool,
    #[arg(value_name = "PATHS", value_hint = clap::ValueHint::AnyPath)]
    paths: Vec<PathBuf>,
}

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    paths: Vec<String>,
    add: bool,
    #[serde(default)]
    wait: bool,
}

pub fn run() -> Result<()> {
    let args = Args::parse();
    #[cfg(target_os = "linux")]
    if args.admin || util::sudo_edit::invoked_by_sudo() {
        anyhow::ensure!(!args.add, "sudoedit only opens files");
        let socket = std::env::var_os("ZED_REMOTE_CLI_SOCKET")
            .map(PathBuf::from)
            .or_else(|| {
                // sudo can clear ZED_REMOTE_CLI_SOCKET and pass only "zed" as
                // argv[0]. The session socket is beside the launcher symlink.
                let mut launcher = PathBuf::from(std::env::args_os().next()?);
                if !launcher.is_absolute() && util::sudo_edit::invoked_by_sudo() {
                    let command = std::env::var("SUDO_COMMAND").ok()?;
                    launcher = PathBuf::from(command.split_whitespace().next()?);
                }
                (launcher.is_absolute() && launcher.file_name()? == "zed")
                    .then(|| launcher.with_file_name("cli.sock"))
            })
            .context("run this command in a connected Zed SSH terminal")?;
        return util::sudo_edit::edit(args.paths, Some(&socket));
    }
    let socket = std::env::var_os("ZED_REMOTE_CLI_SOCKET")
        .context("run this command in a connected Zed SSH terminal")?;
    let paths = args.paths;
    #[cfg(target_os = "linux")]
    let paths = if !args.add && !paths.is_empty() {
        let mut ordinary = Vec::new();
        let mut protected = Vec::new();
        for path in paths {
            if util::sudo_edit::request_access(&path)? {
                protected.push(path);
            } else {
                ordinary.push(path);
            }
        }
        if !protected.is_empty() {
            util::sudo_edit::edit(protected, Some(Path::new(&socket)))?;
            if ordinary.is_empty() {
                return Ok(());
            }
        }
        ordinary
    } else {
        paths
    };
    let paths = resolve_paths(paths, &std::env::current_dir()?)?;
    let request = serde_json::to_vec(&Request {
        paths,
        add: args.add,
        wait: args.wait,
    })?;
    anyhow::ensure!(request.len() <= MAX_MESSAGE_BYTES, "paths are too long");
    let mut stream = std::os::unix::net::UnixStream::connect(socket)
        .context("cannot reach Zed; reconnect the project and open a new terminal")?;
    stream.set_read_timeout((!args.wait).then_some(REQUEST_TIMEOUT))?;
    stream.set_write_timeout(Some(REQUEST_TIMEOUT))?;
    stream.write_all(&(request.len() as u32).to_be_bytes())?;
    stream.write_all(&request)?;
    let mut length = [0; 4];
    stream.read_exact(&mut length)?;
    let length = u32::from_be_bytes(length) as usize;
    anyhow::ensure!(length <= MAX_MESSAGE_BYTES, "invalid response size");
    let mut response = vec![0; length];
    stream.read_exact(&mut response)?;
    let response: std::result::Result<(), String> = serde_json::from_slice(&response)?;
    response.map_err(anyhow::Error::msg)
}

fn resolve_paths(mut paths: Vec<PathBuf>, cwd: &Path) -> Result<Vec<String>> {
    if paths.is_empty() {
        paths.push(cwd.to_path_buf());
    }
    anyhow::ensure!(paths.len() <= 64, "expected at most 64 paths");
    paths
        .into_iter()
        .map(|path| {
            let path = cwd.join(path);
            let path = match path.canonicalize() {
                Ok(path) => {
                    anyhow::ensure!(
                        path.is_dir() || path.is_file(),
                        "{} is not a regular file or folder",
                        path.display()
                    );
                    path
                }
                Err(error)
                    if error.kind() == std::io::ErrorKind::NotFound
                        && !path.is_symlink()
                        && !path.as_os_str().as_encoded_bytes().ends_with(b"/")
                        && path.parent().is_some_and(Path::is_dir) =>
                {
                    // The project resolves the parent and opens a new buffer on this path.
                    path
                }
                Err(error) => {
                    return Err(error).with_context(|| format!("cannot open {}", path.display()));
                }
            };
            path.into_os_string()
                .into_string()
                .map_err(|_| anyhow::anyhow!("path is not UTF-8"))
        })
        .collect()
}

pub(crate) struct TerminalCli {
    directory: TempDir,
    _task: Task<()>,
}

impl TerminalCli {
    pub(crate) fn new(cx: &mut Context<HeadlessProject>) -> Result<Self> {
        // A private, short-lived directory prevents other users from sending requests
        // and avoids leaving a launcher that targets a later, unrelated session.
        use std::os::unix::fs::PermissionsExt as _;
        let directory = tempfile::Builder::new()
            .prefix("zed-cli-")
            .permissions(std::fs::Permissions::from_mode(0o700))
            .tempdir()?;
        let socket = directory.path().join("cli.sock");
        let listener = UnixListener::bind(&socket)?;
        std::os::unix::fs::symlink(std::env::current_exe()?, directory.path().join("zed"))?;
        let task = cx.spawn(async move |project, cx| {
            loop {
                let (mut stream, _) = match listener.accept().await {
                    Ok(connection) => connection,
                    Err(error) => {
                        log::error!("Zed terminal launcher: {error:#}");
                        break;
                    }
                };
                // A sudoedit session can last for hours. Keep accepting other terminals
                // and never hold the project alive while waiting for a tab to close.
                let project = project.clone();
                cx.spawn(async move |cx| {
                    let result = async {
                        let request = read_request(&mut stream).fuse();
                        let timeout = cx.background_executor().timer(REQUEST_TIMEOUT).fuse();
                        futures::pin_mut!(request, timeout);
                        let request = futures::select! {
                            request = request => request?,
                            _ = timeout => anyhow::bail!("reading terminal request timed out"),
                        };
                        let project = project.upgrade().context("remote project was closed")?;
                        let open = HeadlessProject::open_terminal_paths(
                            project,
                            request.paths,
                            request.add,
                            request.wait,
                            cx.clone(),
                        )
                        .fuse();
                        if request.wait {
                            return open.await;
                        }
                        futures::pin_mut!(open);
                        futures::select! {
                            result = open => result,
                            _ = timeout => Err(anyhow::anyhow!("opening paths timed out")),
                        }
                    }
                    .await;
                    write_response(&mut stream, result).await.log_err();
                })
                .detach();
            }
        });
        Ok(Self {
            directory,
            _task: task,
        })
    }

    pub(crate) fn directory(&self) -> &Path {
        self.directory.path()
    }

    pub(crate) fn socket(&self) -> PathBuf {
        self.directory.path().join("cli.sock")
    }
}

async fn read_request(stream: &mut UnixStream) -> Result<Request> {
    let mut length = [0; 4];
    stream.read_exact(&mut length).await?;
    let length = u32::from_be_bytes(length) as usize;
    anyhow::ensure!(length <= MAX_MESSAGE_BYTES, "path request is too large");
    let mut request = vec![0; length];
    stream.read_exact(&mut request).await?;
    let request: Request = serde_json::from_slice(&request)?;
    anyhow::ensure!(
        !request.paths.is_empty() && request.paths.len() <= 64,
        "expected 1 to 64 paths"
    );
    Ok(request)
}

async fn write_response(stream: &mut UnixStream, result: Result<()>) -> Result<()> {
    let response = serde_json::to_vec(&result.map_err(|error| format!("{error:#}")))?;
    anyhow::ensure!(response.len() <= MAX_MESSAGE_BYTES, "response is too large");
    stream
        .write_all(&(response.len() as u32).to_be_bytes())
        .await?;
    stream.write_all(&response).await?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_current_and_explicit_folders() -> Result<()> {
        let temporary = tempfile::tempdir()?;
        let folder = temporary.path().join("folder with spaces");
        std::fs::create_dir(&folder)?;
        let expected = vec![folder.canonicalize()?.to_string_lossy().into_owned()];
        assert_eq!(resolve_paths(vec![], &folder)?, expected);
        assert_eq!(resolve_paths(vec![".".into()], &folder)?, expected);
        assert_eq!(
            resolve_paths(vec!["folder with spaces".into()], temporary.path())?,
            expected
        );
        assert_eq!(
            resolve_paths(vec![folder.clone()], temporary.path())?,
            expected
        );
        std::fs::write(temporary.path().join("file"), "data")?;
        assert_eq!(
            resolve_paths(vec!["file".into()], temporary.path())?,
            vec![
                temporary
                    .path()
                    .join("file")
                    .canonicalize()?
                    .to_string_lossy()
                    .into_owned()
            ]
        );
        assert!(Args::try_parse_from(["zed", "--wait", "file"]).is_ok());
        assert!(Args::try_parse_from(["zed", "--wait", "--add", "."]).is_err());
        assert_eq!(
            resolve_paths(vec!["solve.py".into()], &folder)?,
            vec![folder.join("solve.py").to_string_lossy()]
        );
        assert!(!folder.join("solve.py").exists());
        assert!(resolve_paths(vec!["missing/solve.py".into()], &folder).is_err());
        assert!(resolve_paths(vec!["missing/".into()], &folder).is_err());
        std::os::unix::fs::symlink("missing", folder.join("broken"))?;
        assert!(resolve_paths(vec!["broken".into()], &folder).is_err());
        assert!(Args::try_parse_from(["zed", "--new"]).is_err());
        assert!(Args::try_parse_from(["zed", "--add", "."]).is_ok());
        Ok(())
    }

    #[test]
    fn rejects_oversized_and_invalid_requests() -> Result<()> {
        smol::block_on(async {
            for body in [
                b"[]".to_vec(),
                b"not json".to_vec(),
                serde_json::to_vec(&Request {
                    paths: vec!["/tmp".into(); 65],
                    add: false,
                    wait: false,
                })?,
                serde_json::to_vec(&Request {
                    paths: vec![],
                    add: true,
                    wait: false,
                })?,
            ] {
                let (mut sender, mut receiver) = UnixStream::pair()?;
                sender.write_all(&(body.len() as u32).to_be_bytes()).await?;
                sender.write_all(&body).await?;
                assert!(read_request(&mut receiver).await.is_err());
            }
            let (mut sender, mut receiver) = UnixStream::pair()?;
            sender
                .write_all(&((MAX_MESSAGE_BYTES + 1) as u32).to_be_bytes())
                .await?;
            assert!(read_request(&mut receiver).await.is_err());
            Ok(())
        })
    }
}
