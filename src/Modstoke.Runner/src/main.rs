// Starts a game (or its dedicated server) with Modstoke loaded from a Modstoke home, so nothing of
// Modstoke's sits in the game folder, and moves an existing install out of the game folder into such a home.
//
// Windows searches the DLL directory a parent sets right after the child's own folder, and the game's UnityPlayer.dll
// imports winhttp.dll, so the Native Host in <home>\boot loads before il2cpp or Mono starts.
mod home;
mod processes;
mod report;

use std::ffi::{OsStr, OsString, c_void};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};

#[link(name = "kernel32")]
unsafe extern "system" {
    fn SetDllDirectoryW(path: *const u16) -> i32;
    fn GetConsoleProcessList(list: *mut u32, count: u32) -> u32;
    fn FreeConsole() -> i32;
    fn SetConsoleCtrlHandler(handler: Option<unsafe extern "system" fn(u32) -> i32>, add: i32) -> i32;
    fn CreateJobObjectW(attributes: *const c_void, name: *const u16) -> *mut c_void;
    fn SetInformationJobObject(job: *mut c_void, class: i32, info: *const c_void, length: u32) -> i32;
    fn AssignProcessToJobObject(job: *mut c_void, process: *mut c_void) -> i32;
}

// JOBOBJECT_EXTENDED_LIMIT_INFORMATION, for JobObjectExtendedLimitInformation (9).
#[repr(C)]
#[derive(Default)]
struct JobLimits {
    per_process_user_time: i64,
    per_job_user_time: i64,
    flags: u32,
    minimum_working_set: usize,
    maximum_working_set: usize,
    active_processes: u32,
    affinity: usize,
    priority_class: u32,
    scheduling_class: u32,
    io: [u64; 6],
    process_memory: usize,
    job_memory: usize,
    peak_process_memory: usize,
    peak_job_memory: usize,
}

const _: () = assert!(size_of::<JobLimits>() == 144);
const KILL_ON_JOB_CLOSE: u32 = 0x2000;
const SILENT_BREAKAWAY_OK: u32 = 0x1000;

// Whoever ends this runner ends the game with it: Steam's Stop, or Manager stopping a server it started. Only the game
// is held; what it opens itself (a browser for a link, its crash handler) stays free, so closing the game can't take
// a browser with it.
fn end_with_runner(child: &std::process::Child) -> Result<(), std::io::Error> {
    use std::os::windows::io::AsRawHandle;
    let limits = JobLimits { flags: KILL_ON_JOB_CLOSE | SILENT_BREAKAWAY_OK, ..JobLimits::default() };
    unsafe {
        // The handle stays open for the runner's life; Windows closes it when the runner ends, however it ends.
        let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if job.is_null()
            || SetInformationJobObject(job, 9, (&limits as *const JobLimits).cast(), size_of::<JobLimits>() as u32) == 0
            || AssignProcessToJobObject(job, child.as_raw_handle()) == 0
        {
            return Err(std::io::Error::last_os_error());
        }
    }
    Ok(())
}

const USAGE: &str = "\
modstoke-run [--home <dir>] [--vanilla] [--no-app-id] [<game exe>] [game arguments...]
    Starts the game with Modstoke from the home (default: this exe's folder). Without an exe it starts the one the
    home was moved from. As a Steam launch option: \"<this exe>\" %command%
modstoke-run move-in <game folder or exe> [--home <dir>] [--dry-run] [--json]
    Moves Modstoke's files (and RedLoader's mods, libs and settings) out of the game folder into a home, which is
    %LOCALAPPDATA%\\Modstoke\\<game> unless named. The game must be closed.
modstoke-run move-out [--home <dir>] [--dry-run] [--json]
    Puts everything move-in carried into the home back in the game folder.
modstoke-run status [--home <dir>] [--json]
    Shows where each moved item is and whether the game folder holds anything of Modstoke's.
--json prints one JSON object instead of lines, for Modstoke Manager.";

fn wide(value: &OsStr) -> Vec<u16> {
    value.encode_wide().chain(Some(0)).collect()
}

fn fail(code: u8, message: impl std::fmt::Display) -> ExitCode {
    eprintln!("modstoke-run: {message}");
    ExitCode::from(code)
}

fn own_folder() -> PathBuf {
    std::env::current_exe().ok().and_then(|exe| exe.parent().map(Path::to_path_buf)).unwrap_or_default()
}

fn main() -> ExitCode {
    let args: Vec<OsString> = std::env::args_os().skip(1).collect();
    let command = args.first().and_then(|arg| arg.to_str()).unwrap_or_default();
    let (options, json) = match command {
        "move-in" | "move-out" | "status" => match MoveOptions::parse(&args[1..], command == "move-in") {
            Ok(options) => {
                let json = options.json;
                (options.home_or_own(command), json)
            }
            Err(message) => return fail(1, message),
        },
        "help" | "--help" | "-h" | "/?" => {
            println!("{USAGE}");
            return ExitCode::SUCCESS;
        }
        _ => return start(args),
    };
    // Each command prints its report, error included, once it gets that far; a failure before that (no game, a running
    // game, a home already in use) has no report, so with --json it still prints an object.
    let (error, reported) = match command {
        "move-in" => match &options.target {
            None => (Some("name the game folder or its exe".to_string()), false),
            Some(target) => match home::move_in(target, options.home.clone(), options.dry_run) {
                Ok(report) => {
                    if json { report::move_in_json(&report) } else { report::move_in_text(&report) }
                    (report.error, true)
                }
                Err(error) => (Some(error), false),
            },
        },
        "move-out" => match home::move_out(options.home.as_deref().unwrap_or(Path::new("")), options.dry_run) {
            Ok(report) => {
                if json { report::move_out_json(&report) } else { report::move_out_text(&report) }
                (report.error, true)
            }
            Err(error) => (Some(error), false),
        },
        _ => {
            let home = options.home.as_deref().unwrap_or(Path::new(""));
            match home::status(home) {
                Ok(status) => {
                    if json { report::status_json(home, status.as_ref()) } else { report::status_text(home, status.as_ref()) }
                    (None, true)
                }
                Err(error) => (Some(error), false),
            }
        }
    };
    match error {
        None => ExitCode::SUCCESS,
        Some(message) => {
            if json && !reported {
                report::failure_json(command, &message);
            }
            fail(1, message)
        }
    }
}

#[derive(Default)]
struct MoveOptions {
    target: Option<PathBuf>,
    home: Option<PathBuf>,
    dry_run: bool,
    json: bool,
}

impl MoveOptions {
    fn parse(args: &[OsString], takes_target: bool) -> Result<MoveOptions, String> {
        let mut options = MoveOptions::default();
        let mut args = args.iter();
        while let Some(arg) = args.next() {
            match arg.to_str() {
                Some("--home") => options.home = Some(PathBuf::from(args.next().ok_or("--home needs a folder")?)),
                Some("--dry-run") => options.dry_run = true,
                Some("--json") => options.json = true,
                _ if takes_target && options.target.is_none() => options.target = Some(PathBuf::from(arg)),
                _ => return Err(format!("unexpected {}\n{USAGE}", arg.to_string_lossy())),
            }
        }
        Ok(options)
    }

    // move-out and status work on the home this runner sits in unless one is named.
    fn home_or_own(mut self, command: &str) -> MoveOptions {
        if command != "move-in" && self.home.is_none() {
            self.home = Some(own_folder());
        }
        self
    }
}

// The game or server shares this console when started from a terminal or by Manager; Ctrl+C there is for it, and this
// process waits for it to finish shutting down rather than ending first.
// Whether Windows gives `exe` a console (the dedicated server) rather than a window (the game): the PE header's subsystem.
fn is_console_program(exe: &Path) -> bool {
    use std::io::Read;
    let mut head = Vec::with_capacity(4096);
    let read = std::fs::File::open(exe).and_then(|file| file.take(4096).read_to_end(&mut head));
    let at = |offset: usize, size: usize| head.get(offset..offset + size);
    let Some(pe) = read.ok().and(at(0x3C, 4)).map(|bytes| u32::from_le_bytes(bytes.try_into().unwrap()) as usize) else {
        return false;
    };
    // The optional header follows the 4-byte signature and the 20-byte file header; Subsystem is 68 bytes into it.
    at(pe + 24 + 68, 2).is_some_and(|bytes| u16::from_le_bytes(bytes.try_into().unwrap()) == 3)
}

unsafe extern "system" fn leave_interrupt_to_game(event: u32) -> i32 {
    (event == 0 || event == 1) as i32
}

fn start(args: Vec<OsString>) -> ExitCode {
    let mut args = args.into_iter().peekable();
    let (mut home, mut boot, mut vanilla, mut app_id) = (None, None, false, true);
    while let Some(arg) = args.peek() {
        match arg.to_str() {
            Some("--home") => {
                args.next();
                home = args.next().map(PathBuf::from);
            }
            Some("--boot") => {
                args.next();
                boot = args.next().map(PathBuf::from);
            }
            Some("--vanilla") => {
                args.next();
                vanilla = true;
            }
            Some("--no-app-id") => {
                args.next();
                app_id = false;
            }
            Some("--") => {
                args.next();
                break;
            }
            _ => break,
        }
    }
    let home = home.unwrap_or_else(own_folder);
    let boot = boot.unwrap_or_else(|| home.join("boot"));

    // An exe named first (as Steam's %command% does) is the one to start; otherwise the one the home was moved from,
    // and everything left goes to it as arguments.
    let named = args.peek().is_some_and(|arg| arg.to_string_lossy().to_lowercase().ends_with(".exe"));
    let game = if named {
        PathBuf::from(args.next().unwrap_or_default())
    } else {
        match home::Record::read(&home) {
            Ok(Some(record)) => record.game_dir.join(&record.exe),
            Ok(None) => return fail(2, format!("name the game's exe; {} was not moved into from a game folder", home.display())),
            Err(error) => return fail(2, error),
        }
    };
    let game_dir = game.parent().map(Path::to_path_buf).unwrap_or_default();

    let mut command = Command::new(&game);
    command.args(args).current_dir(&game_dir);
    // Steam sets these when it starts the game; a start from here needs them to attach to the running Steam.
    if app_id && std::env::var_os("SteamAppId").is_none() {
        let exe = game.file_name().unwrap_or_default().to_string_lossy();
        if let Some(id) = home::app_id(&game_dir, &exe) {
            command.env("SteamAppId", id).env("SteamGameId", id);
        }
    }
    if !vanilla {
        let host = home::host_name(&game_dir);
        if game_dir.join(host).exists() {
            return fail(3, format!(
                "{} has a {host} of its own, which Windows loads before ours; `modstoke-run move-in` carries \
                 Modstoke's out, or start with --vanilla",
                game_dir.display()
            ));
        }
        if !boot.join(host).is_file() {
            return fail(4, format!("no {host} in {}", boot.display()));
        }
        if unsafe { SetDllDirectoryW(wide(boot.as_os_str()).as_ptr()) } == 0 {
            return fail(5, format!("Windows refused {} as the DLL directory", boot.display()));
        }
    }

    // Started from Steam or a shortcut, Windows opened a console just for this runner, which would sit open for the
    // whole session. Asked before the start: a server only joins the console once it runs.
    let mut ids = [0u32; 4];
    let own_console = unsafe { GetConsoleProcessList(ids.as_mut_ptr(), ids.len() as u32) } == 1;

    let mut child = match command.spawn() {
        Ok(child) => child,
        Err(error) => return fail(6, format!("could not start {}: {error}", game.display())),
    };
    println!(
        "modstoke-run: started {} as {}{}",
        game.display(),
        child.id(),
        if vanilla { " without Modstoke" } else { "" }
    );
    if let Err(error) = end_with_runner(&child) {
        println!("modstoke-run: the game won't end with this runner ({error})");
    }
    unsafe { SetConsoleCtrlHandler(Some(leave_interrupt_to_game), 1) };
    // The dedicated server is a console program and shares this console: Ctrl+C there reaches it, so it stays.
    if own_console && !is_console_program(&game) {
        unsafe { FreeConsole() };
    }
    match child.wait() {
        Ok(status) => {
            println!("modstoke-run: the game exited ({status})");
            ExitCode::from(status.code().unwrap_or(1) as u8)
        }
        Err(error) => fail(1, format!("lost the game process: {error}")),
    }
}
