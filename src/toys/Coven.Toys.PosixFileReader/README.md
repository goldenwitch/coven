# Coven.Toys.PosixFileReader

Console file reader. Type a relative path and the POSIX FileSystem daemon reads it from a sandboxed root and prints the content.

## Prerequisites

None (no API keys required).

## Configuration

| Variable | Description | Default |
|----------|-------------|---------|
| `FS_ROOT` | Sandbox root that reads are confined to | Current directory |

## How to Run

```bash
FS_ROOT=/path/to/files dotnet run
```

Type a path relative to the root, such as `notes.txt` or `docs/readme.md`. Successful reads print the file content. Failures print as `[Kind] message`, for example `[NotFound]` for a missing file or `[AccessDenied]` for a path that escapes the root (`../`, or a symlink pointing outside it).

## What it Shows

- A covenant wiring console chat straight to the FileSystem branch: `ChatAfferent → FileRead`, `FileContent → ChatEfferent` and `FileFailure → ChatEfferent`.
- Sandbox enforcement in `Coven.FileSystem.Posix`.

The routes and the root are in `Program.cs`; change them there to try other mappings.
