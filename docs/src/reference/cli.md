---
title: CLI Reference
description: "Reference for Zed's command-line interface (CLI), including opening files and directories, integrating with tools, and controlling Zed from scripts."
---

# CLI Reference

Use Zed's command-line interface (CLI) to open files and directories, integrate with other tools, and control Zed from scripts.

## Installation

**macOS:** Run the {#action cli::InstallCliBinary} command from the command palette ({#kb command_palette::Toggle}) to install the `zed` CLI to `/usr/local/bin/zed`.

**Linux:** The CLI is included with Zed packages. The binary name may vary by distribution (commonly `zed` or `zeditor`).

**Windows:** The CLI is included with Zed. Add the `bin` folder in Zed's installation directory to your PATH, or use the full path to `bin\zed.exe`.

## Usage

```sh
zed [OPTIONS] [PATHS]...
```

## Opening Files and Directories

Open the terminal's current folder:

```sh
zed
zed .
```

Both commands open the same folder. Explicit paths keep their usual meaning;
quote paths that contain spaces. A diff-only invocation does not also open the
current folder.

Open a file:

```sh
zed myfile.txt
```

If the file does not exist, Zed opens an empty tab with that name. The first
save creates the file in the specified directory.

Open a directory as a workspace:

```sh
zed ~/projects/myproject
```

Open multiple files or directories:

```sh
zed file1.txt file2.txt ~/projects/myproject
```

To add a folder to the current project, use `zed --add path/to/folder`. To open
it in a new window, use `zed --new path/to/folder`. Without either flag, the
`cli_default_open_behavior` setting controls where the project opens.

Open a file at a specific line and column:

```sh
zed myfile.txt:42        # Open at line 42
zed myfile.txt:42:10     # Open at line 42, column 10
```

## Editing protected files

Run `zed filename` as usual. For an existing regular file that you cannot
read or write, Zed asks whether to edit a protected copy. Choose **Yes** to
continue or **No** to cancel. Files you can already edit open immediately.

**Save and close the tab** to apply a protected edit to the original file.
Keep the terminal open until the command finishes. Saving alone updates only
the working copy.

On Linux, including Linux SSH terminals, answer `y` at the terminal prompt.
The editor runs as your normal user. You need permission to use `sudoedit`
for the target file. Without a controlling terminal, Zed keeps your current
permissions. You can also request protected editing explicitly.

```sh
zed /etc/hosts
zed --admin /etc/hosts
sudo zed /etc/hosts
```

Use `sudo zed` only with a trusted system installation on sudo's search path.
For a per-user installation or a Zed SSH terminal, use `zed --admin`.
The system may reject symbolic links or files inside writable directories.

On Windows, use the CLI in the installation's `bin` folder. A dialog asks
whether to edit a working copy. Windows may ask you to confirm replacement
and approve the copy as an administrator. Use `--admin` with one file to
request protected editing explicitly.

```powershell
zed "C:\Windows\System32\drivers\etc\hosts"
zed --admin "C:\Windows\System32\drivers\etc\hosts"
```

If the original changed during editing or Windows cancels the copy, the CLI
prints the path to your saved working copy so you can recover your edits.

## From a Zed SSH Terminal

In a newly opened terminal in a connected Linux or macOS SSH project, `zed`
opens the terminal's current folder as a separate project in the same window's
project sidebar. You can also pass one or more existing folders:

```sh
zed
zed .
zed /root/things
zed --add "/home/me/folder with spaces"
```

Repeating the same project paths activates the existing project. Your original
project stays in the sidebar. Use `zed --add path/to/folder` to add folders to the
terminal's current project instead; those folders appear in its Project Panel.

Files open as tabs in the connected project. For example, `zed solve.py`
opens an empty tab if `solve.py` is missing. Save to create it in the
terminal's current directory. The parent directory must exist. Use separate commands
for files and folders. Use `--wait` to wait for the file tabs to close.
The SSH launcher supports `--add` for folders only. It does not support
`--new` or diffs.

```sh
zed README.md "notes for today.txt"
zed --wait ./settings.json
zed --admin /etc/hosts  # Linux SSH host with sudoedit
```

Open a new terminal after updating Zed and reconnecting the SSH project. The
launcher is available for that session; it does not change your shell profile
or install a graphical application on the remote host. Bash, Zsh, POSIX shells,
and Fish restore the launcher on `PATH` after startup. Other shells must preserve
the inherited `PATH`. Terminals outside Zed's SSH connection do not receive this
launcher.

From your local terminal, you can open a remote project with:

```sh
zed "ssh://user@host/path/to/folder"
```

See [Remote Development](../remote-development.md) for SSH setup.

## Options

### `-w`, `--wait`

Wait for all opened files to be closed before the CLI exits. When opening a directory, waits until the window is closed.

This is useful for integrating Zed with tools that expect an editor to block until editing is complete (e.g., `git commit`):

```sh
export EDITOR="zed --wait"
git commit  # Opens Zed and waits for you to close the commit message file
```

### `-n`, `--new`

Open paths in a new workspace window, even if the paths are already open in an existing window:

```sh
zed -n ~/projects/myproject
```

### `-a`, `--add`

Add paths to an existing project, preferring a matching project and then the
focused window's active local project. Open a new window if no local project is
open:

```sh
zed -a newfile.txt
```

### `-r`, `--reuse`

Reuse an existing window, replacing its current workspace with the new paths:

```sh
zed -r ~/projects/different-project
```

### `-e`, `--existing`

Open paths in an existing Zed window instead of creating a new one:

```sh
zed -e myfile.txt
```

By default (without `-n`, `-a`, `-r`, or `-e`), directories open in the current window's sidebar. You can change this default with the `cli_default_open_behavior` setting. See [Windows & Projects](../windows-and-projects.md) for more details.

### `--diff <OLD_PATH> <NEW_PATH>`

Open a diff view comparing two files. Can be specified multiple times:

```sh
zed --diff file1.txt file2.txt
zed --diff old.rs new.rs --diff old2.rs new2.rs
```

### `--foreground`

Run Zed in the foreground, keeping the terminal attached. Useful for debugging:

```sh
zed --foreground
```

### `--user-data-dir <DIR>`

Use a custom directory for all user data (database, extensions, logs) instead of the default location:

```sh
zed --user-data-dir ~/.zed-custom
```

Default locations:

- **macOS:** `~/Library/Application Support/Zed`
- **Linux:** `$XDG_DATA_HOME/zed` (typically `~/.local/share/zed`)
- **Windows:** `%LOCALAPPDATA%\Zed`

### `-v`, `--version`

Print Zed's version and exit:

```sh
zed --version
```

### `--completions <SHELL>`

Generate shell completions for the `zed` CLI:

#### Bash

Add to `~/.bashrc`:

```bash
eval "$(zed --completions bash)"
```

#### Elvish

Add to `~/.config/elvish/rc.elv`:

```elvish
set edit:completion:arg-completer[zed] = { |@args|
    eval (zed --completions elvish | slurp)
    $edit:completion:arg-completer[zed] $@args
}
```

#### Fish

Add to `~/.config/fish/config.fish`:

```fish
zed --completions fish | source
```

#### Nushell

Add to `~/.config/nushell/config.nu`:

```nu
mkdir ($nu.data-dir | path join "vendor/autoload")
^zed --completions nushell | save --force ($nu.data-dir | path join "vendor/autoload/zed.nu")
```

#### Powershell

Add to `$PROFILE`:

```powershell
(&zed --completions powershell) | Out-String | Invoke-Expression
```

#### Zsh

Add to `~/.zshrc`:

```zsh
eval "$(zed --completions zsh)"
```

### `--uninstall`

Uninstall Zed and remove all related files (macOS and Linux only):

```sh
zed --uninstall
```

### `--zed <PATH>`

Specify a custom path to the Zed application or binary:

```sh
zed --zed /path/to/Zed.app myfile.txt
```

## Reading from Standard Input

Read content from stdin by passing `-` as the path:

```sh
echo "Hello, World!" | zed -
cat myfile.txt | zed -
ps aux | zed -
```

This creates a temporary file with the stdin content and opens it in Zed.

## URL Handling

The CLI can open `zed://`, `file://`, and `ssh://` URLs:

```sh
zed zed://settings
zed file:///Users/whatever/.zshrc
zed ssh://me@example.com/abs/path
zed ssh://me@example.com:/abs/path
zed ssh://me@example.com/~/project
zed ssh://me@example.com:~/project
```

## Using Zed as Your Default Editor

Set Zed as your default editor for Git and other tools:

```sh
export EDITOR="zed --wait"
export VISUAL="zed --wait"
```

Add these lines to your shell configuration file (e.g., `~/.bashrc`, `~/.zshrc`).

## macOS: Switching Release Channels

On macOS, you can launch a specific release channel by passing the channel name as the first argument:

```sh
zed --stable myfile.txt
zed --preview myfile.txt
zed --nightly myfile.txt
```

## WSL Integration (Windows)

On Windows, the CLI supports opening paths from WSL distributions. This is handled automatically when launching Zed from within WSL.

## Exit Codes

| Code | Meaning                           |
| ---- | --------------------------------- |
| `0`  | Success                           |
| `1`  | Error (details printed to stderr) |

When using `--wait`, the exit code reflects whether the files were saved before closing.
