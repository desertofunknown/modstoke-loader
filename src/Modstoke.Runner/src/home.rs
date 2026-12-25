// A Modstoke home holds Modstoke's own Modstoke\, BepInEx\ and dotnet\ folders, with the Native Host in boot\.
// move-in carries an install out of a game folder into a home and lists every item in modstoke-home.txt; move-out puts
// them back from that list. Items are moved, never deleted: on one drive by renaming, across drives by a copy that is
// checked before the original goes.
use std::ffi::c_void;
use std::fs;
use std::io::{self, ErrorKind};
use std::path::{Path, PathBuf};

use crate::processes;

pub const RECORD: &str = "modstoke-home.txt";
const RECORD_DONE: &str = "modstoke-home.moved-out.txt";
const FROM_GAME: &str = "from-game-folder";
const FILE_LIST: &str = "openacai-loader-files.json";
const HOST_EXPORT: &[u8] = b"OpenACAI_IsIl2CppBootstrapWindow";
// The games Modstoke starts and their Steam app ids.
const GAMES: [(&str, &str); 4] = [
    ("SonsOfTheForest.exe", "1326470"),
    ("SonsOfTheForestDS.exe", "1326470"),
    ("ROUNDS.exe", "1557740"),
    (GPS5, GPS5_EDITIONS[0].1),
];
// Geo-Political Simulator 5, whose loader is an avicap32.dll with its mods in gps5_mods.
const GPS5: &str = "_start.exe";
// All of Eversim's games start from a _start.exe. The folder of tables tells which one it is: the fifth game, its 2026
// Edition and its 2027 Edition, with their Steam app ids and the names of their homes.
const GPS5_EDITIONS: [(&str, &str, &str); 3] = [
    ("dat_9", "3107770", "GeoPoliticalSimulator5"),
    ("dat_11", "4021780", "GeoPoliticalSimulator2026"),
    ("dat_12", "5218850", "GeoPoliticalSimulator2027"),
];
const GPS5_HOST: &str = "avicap32.dll";
const GPS5_MODS: &str = "gps5_mods";
const GPS5_HOME_EXPORT: &[u8] = b"gps5LoaderRunsFromHome";
const BEPINEX5: &str = "BepInEx\\core\\BepInEx.Preloader.dll";
// doorstop_config.ini paths that are relative to the file's own folder, which is one level down in a home.
const CONFIG_PATHS: [&str; 6] =
    ["target_assembly", "coreclr_path", "corlib_dir", "hostfxr_path", "runtime_config_path", "boot_config_override"];
// Windows' ERROR_NOT_SAME_DEVICE: a rename across drives.
const OTHER_DRIVE: i32 = 17;
// CNG's built-in SHA-256 provider handle (Windows 10 and later).
const SHA256_PROVIDER: usize = 0x41;

#[link(name = "bcrypt")]
unsafe extern "system" {
    fn BCryptHash(
        algorithm: *mut c_void,
        secret: *const u8,
        secret_length: u32,
        input: *const u8,
        input_length: u32,
        output: *mut u8,
        output_length: u32,
    ) -> i32;
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Modstoke,
    Host,
    Config,
    RedLoader,
    Package,
    Leftover,
}

impl Kind {
    const ALL: [Kind; 6] = [Kind::Modstoke, Kind::Host, Kind::Config, Kind::RedLoader, Kind::Package, Kind::Leftover];

    pub fn name(self) -> &'static str {
        match self {
            Kind::Modstoke => "modstoke",
            Kind::Host => "host",
            Kind::Config => "config",
            Kind::RedLoader => "redloader",
            Kind::Package => "package",
            Kind::Leftover => "leftover",
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Kind::Modstoke => "Modstoke",
            Kind::Host => "Native Host",
            Kind::Config => "boot config",
            Kind::RedLoader => "RedLoader's",
            Kind::Package => "package file",
            Kind::Leftover => "Modstoke file",
        }
    }
}

pub struct Item {
    pub kind: Kind,
    /// Relative to the home.
    pub home: String,
    /// Relative to the game folder.
    pub game: String,
}

pub struct Record {
    pub game_dir: PathBuf,
    pub exe: String,
    pub items: Vec<Item>,
}

impl Record {
    pub fn read(home: &Path) -> Result<Option<Record>, String> {
        let path = home.join(RECORD);
        let text = match fs::read_to_string(&path) {
            Ok(text) => text,
            Err(error) if error.kind() == ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(format!("{}: {error}", path.display())),
        };
        let (mut game_dir, mut exe, mut items) = (None, None, Vec::new());
        for line in text.lines() {
            match line.split('\t').collect::<Vec<_>>().as_slice() {
                ["game", dir] => game_dir = Some(PathBuf::from(dir)),
                ["exe", name] => exe = Some(name.to_string()),
                ["item", kind, home_path, game_path] => items.push(Item {
                    kind: Kind::ALL
                        .into_iter()
                        .find(|known| known.name() == *kind)
                        .ok_or_else(|| format!("{}: unknown item kind {kind}", path.display()))?,
                    home: home_path.to_string(),
                    game: game_path.to_string(),
                }),
                _ => {}
            }
        }
        match (game_dir, exe) {
            (Some(game_dir), Some(exe)) => Ok(Some(Record { game_dir, exe, items })),
            _ => Err(format!("{} names no game", path.display())),
        }
    }

    // Written whole before anything moves, so move-out can finish undoing a move that stopped part-way.
    fn write(&self, home: &Path) -> io::Result<()> {
        let mut text = String::from("# What modstoke-run move-in carried here from a game folder; move-out puts it back.\r\n");
        text.push_str(&format!("game\t{}\r\nexe\t{}\r\n", self.game_dir.display(), self.exe));
        for item in &self.items {
            text.push_str(&format!("item\t{}\t{}\t{}\r\n", item.kind.name(), item.home, item.game));
        }
        let staged = home.join(format!("{RECORD}.tmp"));
        fs::write(&staged, text)?;
        fs::rename(&staged, home.join(RECORD))
    }
}

/// The home a move-in uses when none is named: one per game under %LOCALAPPDATA%\Modstoke.
pub fn default_home(game_dir: &Path, exe: &str) -> Option<PathBuf> {
    let base = std::env::var_os("LOCALAPPDATA")?;
    let name = match gps5_edition(game_dir) {
        Some((_, _, home)) => home.as_ref(),
        None => Path::new(exe).file_stem()?,
    };
    Some(PathBuf::from(base).join("Modstoke").join(name))
}

fn absolute(path: &Path) -> PathBuf {
    std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf())
}

fn same_dir(a: &Path, b: &Path) -> bool {
    let tidy = |path: &Path| path.to_string_lossy().trim_end_matches('\\').to_lowercase();
    tidy(a) == tidy(b)
}

fn inside(path: &Path, dir: &Path) -> bool {
    let dir = format!("{}\\", dir.to_string_lossy().trim_end_matches('\\').to_lowercase());
    format!("{}\\", path.to_string_lossy().trim_end_matches('\\').to_lowercase()).starts_with(&dir)
}

/// The game folder and exe for a path that names either.
fn locate_game(target: &Path) -> Result<(PathBuf, String), String> {
    let target = absolute(target);
    if target.is_file() {
        let exe = target.file_name().map(|name| name.to_string_lossy().into_owned()).unwrap_or_default();
        let dir = target.parent().map(Path::to_path_buf).unwrap_or_default();
        return Ok((dir, exe));
    }
    match GAMES.iter().find(|(exe, _)| app_id(&target, exe).is_some() && target.join(exe).is_file()) {
        Some((exe, _)) => Ok((target, exe.to_string())),
        None => Err(format!("{} has none of {}", target.display(), GAMES.map(|(exe, _)| exe).join(", "))),
    }
}

pub fn app_id(game_dir: &Path, exe: &str) -> Option<&'static str> {
    let (known, id) = GAMES.iter().find(|(known, _)| known.eq_ignore_ascii_case(exe))?;
    if *known == GPS5 { gps5_edition(game_dir).map(|(_, id, _)| id) } else { Some(*id) }
}

fn gps5_edition(game_dir: &Path) -> Option<(&'static str, &'static str, &'static str)> {
    let edition = GPS5_EDITIONS.into_iter().find(|(tables, ..)| game_dir.join(tables).is_dir())?;
    game_dir.join(GPS5).is_file().then_some(edition)
}

fn is_gps5(game_dir: &Path) -> bool {
    gps5_edition(game_dir).is_some()
}

/// The DLL Windows loads with the game that starts the loader.
pub fn host_name(game_dir: &Path) -> &'static str {
    if is_gps5(game_dir) { GPS5_HOST } else { "winhttp.dll" }
}

// Mono games run their mods on BepInEx 5, which a home keeps as it is and starts with Modstoke's Native Host.
fn runs_bepinex5(game_dir: &Path) -> bool {
    game_dir.join("MonoBleedingEdge").is_dir() && game_dir.join(BEPINEX5).is_file()
}

/// Refuses while the game, its crash handler or anything run from an item being moved is running. Other folders inside
/// the game folder (a modding workspace, say) don't count.
fn refuse_if_running(game_dir: &Path, items: &[Item]) -> Result<(), String> {
    let me = std::process::id();
    let list: Vec<String> = processes::running_from(game_dir)
        .into_iter()
        .filter(|(id, path)| {
            *id != me
                && (path.parent().is_some_and(|dir| same_dir(dir, game_dir))
                    || items.iter().any(|item| inside(path, &game_dir.join(&item.game))))
        })
        .map(|(id, path)| format!("{} ({id})", path.display()))
        .collect();
    if list.is_empty() {
        return Ok(());
    }
    Err(format!("close what runs from the game folder first: {}", list.join(", ")))
}

fn has_export(path: &Path, export: &[u8]) -> bool {
    fs::read(path).is_ok_and(|bytes| bytes.windows(export.len()).any(|window| window == export))
}

// The Native Host carries this export, which UnityDoorstop and other loaders' winhttp.dll don't have.
fn is_native_host(path: &Path) -> bool {
    has_export(path, HOST_EXPORT)
}

// A Native Host from before Modstoke could run from a home names its project but lacks the export.
fn is_older_host(path: &Path) -> bool {
    fs::read(path).is_ok_and(|bytes| {
        [b"OpenACAI".as_slice(), b"Modstoke"].iter().any(|mark| bytes.windows(mark.len()).any(|window| window == *mark))
    })
}

// A boot config is Modstoke's when it starts Modstoke's Bootstrap.
fn is_our_config(path: &Path) -> bool {
    fs::read_to_string(path).is_ok_and(|text| {
        text.lines().any(|line| {
            line.split_once('=').is_some_and(|(key, value)| {
                let value = value.to_lowercase();
                key.trim().eq_ignore_ascii_case("target_assembly")
                    && (value.contains("modstoke.bootstrap") || value.contains("openacai"))
            })
        })
    })
}

// The only folder named <version> under `dir`, for the .NET paths a new boot config names.
fn only_version(dir: &Path) -> Option<String> {
    let mut names = fs::read_dir(dir).ok()?.filter_map(Result::ok).filter(|entry| entry.path().is_dir());
    let name = names.next()?.file_name().to_string_lossy().into_owned();
    names.next().is_none().then_some(name)
}

fn mono_config() -> String {
    format!(
        "[General]\r\nenabled = true\r\ntarget_assembly = ..\\{BEPINEX5}\r\nredirect_output_log = false\r\n\
         boot_config_override =\r\nignore_disable_switch = false\r\n"
    )
}

/// A doorstop_config.ini for the home's boot\, for an install whose own config wasn't Modstoke's to move. Its paths are
/// relative, so they hold once the install's dotnet\ sits beside boot\ in the home.
fn new_config(install: &Path, runtime_root: &str) -> Result<String, String> {
    let shared = install.join("dotnet\\shared\\Microsoft.NETCore.App");
    let fxr = install.join("dotnet\\host\\fxr");
    let (Some(runtime), Some(host)) = (only_version(&shared), only_version(&fxr)) else {
        return Err(format!("{} holds no single .NET runtime to name in a new boot config", install.join("dotnet").display()));
    };
    Ok(format!(
        "# General options for Unity Doorstop\r\n[General]\r\nenabled = true\r\n\
         target_assembly = ..\\{runtime_root}\\Runtime\\Modstoke.Bootstrap.dll\r\nredirect_output_log = false\r\n\
         boot_config_override =\r\nignore_disable_switch = false\r\n\r\n[Il2Cpp]\r\n\
         coreclr_path = ..\\dotnet\\shared\\Microsoft.NETCore.App\\{runtime}\\coreclr.dll\r\n\
         corlib_dir = ..\\dotnet\\shared\\Microsoft.NETCore.App\\{runtime}\r\n\
         hostfxr_path = ..\\dotnet\\host\\fxr\\{host}\\hostfxr.dll\r\n\
         runtime_config_path = ..\\{runtime_root}\\Runtime\\Modstoke.Loader.runtimeconfig.json\r\n"
    ))
}

// Modstoke's own logs, backups and markers from earlier installs, and Manager's update lock: no game or other tool
// names files this way.
fn is_leftover(name: &str) -> bool {
    let name = name.to_lowercase();
    let log = name.ends_with(".log");
    name.starts_with("openacai")
        || name.starts_with("modstoke")
        || name == ".openacai-native-update.lock"
        || (log && (name.starts_with("doorstop_") || name.starts_with("preloader_")))
        || name.contains(".openacai-backup-")
}

fn is_vortex(name: &str) -> bool {
    let name = name.to_lowercase();
    name.starts_with("vortex.deployment") || name.ends_with(".vortex_backup")
}

/// Files Vortex's own record says it deployed into the game folder and that are still there.
fn vortex_files(game_dir: &Path) -> Vec<String> {
    let mut files = Vec::new();
    let Ok(entries) = fs::read_dir(game_dir) else { return files };
    for entry in entries.filter_map(Result::ok) {
        let name = entry.file_name().to_string_lossy().to_lowercase();
        if !(name.starts_with("vortex.deployment") && name.ends_with(".json")) {
            continue;
        }
        let Ok(text) = fs::read_to_string(entry.path()) else { continue };
        let Some(listed) = text.find("\"files\"").map(|at| &text[at..]) else { continue };
        for object in listed.split('{').skip(1) {
            let Some(end) = object.find('}') else { continue };
            if let Some(path) = json_string(&object[..end], "relPath").map(|path| path.replace('/', "\\")) {
                if game_dir.join(&path).exists() {
                    files.push(path);
                }
            }
        }
    }
    files
}

fn sha256(path: &Path) -> Option<String> {
    let bytes = fs::read(path).ok()?;
    let length = u32::try_from(bytes.len()).ok()?;
    let mut digest = [0u8; 32];
    let status = unsafe {
        BCryptHash(SHA256_PROVIDER as *mut c_void, std::ptr::null(), 0, bytes.as_ptr(), length, digest.as_mut_ptr(), 32)
    };
    (status == 0).then(|| digest.iter().map(|byte| format!("{byte:02X}")).collect())
}

// The string value of `key` in one flat JSON object.
fn json_string(object: &str, key: &str) -> Option<String> {
    let after = &object[object.find(&format!("\"{key}\""))? + key.len() + 2..];
    let after = after.trim_start().strip_prefix(':')?.trim_start().strip_prefix('"')?;
    let mut value = String::new();
    let mut chars = after.chars();
    loop {
        match chars.next()? {
            '"' => return Some(value),
            '\\' => match chars.next()? {
                'u' => {
                    let code: String = chars.by_ref().take(4).collect();
                    value.push(char::from_u32(u32::from_str_radix(&code, 16).ok()?)?);
                }
                'n' => value.push('\n'),
                't' => value.push('\t'),
                other => value.push(other),
            },
            other => value.push(other),
        }
    }
}

/// The files Modstoke's package installed, as (path relative to the game folder with backslashes, SHA-256), from the
/// file list it left in its Runtime folder, in the game folder or, once moved, in the home.
fn package_files(roots: &[&Path]) -> Vec<(String, String)> {
    let list = roots
        .iter()
        .flat_map(|root| ["Modstoke", "OpenACAI"].map(|name| root.join(name).join("Runtime").join(FILE_LIST)))
        .find(|path| path.is_file());
    let Some(text) = list.and_then(|path| fs::read_to_string(path).ok()) else { return Vec::new() };
    let Some(files) = text.find("\"files\"").map(|at| &text[at..]) else { return Vec::new() };
    files
        .split('{')
        .skip(1)
        .filter_map(|object| {
            let object = &object[..object.find('}')?];
            let path = json_string(object, "path")?.replace('/', "\\");
            Some((path, json_string(object, "sha256")?.to_uppercase()))
        })
        .collect()
}

fn walk(dir: &Path, visit: &mut dyn FnMut(&Path, u64)) -> io::Result<()> {
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let kind = entry.file_type()?;
        if kind.is_dir() {
            walk(&entry.path(), visit)?;
        } else {
            visit(&entry.path(), entry.metadata()?.len());
        }
    }
    Ok(())
}

#[derive(Default)]
pub struct Plan {
    pub items: Vec<Item>,
    pub refusals: Vec<String>,
    pub left: Vec<String>,
}

impl Plan {
    fn add(&mut self, kind: Kind, home: String, game: String) {
        self.items.push(Item { kind, home, game });
    }

    fn has(&self, name: &str) -> bool {
        self.items.iter().any(|item| item.game.eq_ignore_ascii_case(name))
    }
}

/// What in the game folder is Modstoke's, what is RedLoader's that Modstoke now runs from the home, and what stops a
/// move. Anything else (the game, other tools, player files) stays where it is.
fn plan(game_dir: &Path, home: Option<&Path>) -> Result<Plan, String> {
    let entries: Vec<(String, bool)> = fs::read_dir(game_dir)
        .map_err(|error| format!("{}: {error}", game_dir.display()))?
        .filter_map(Result::ok)
        .map(|entry| (entry.file_name().to_string_lossy().into_owned(), entry.path().is_dir()))
        .collect();
    let find = |name: &str, dir: bool| {
        entries.iter().find(|(entry, is_dir)| *is_dir == dir && entry.eq_ignore_ascii_case(name)).map(|(entry, _)| entry.clone())
    };
    let mut plan = Plan::default();
    if is_gps5(game_dir) {
        if let Some(name) = find(GPS5_MODS, true) {
            plan.add(Kind::Modstoke, GPS5_MODS.into(), name);
        }
        if let Some(name) = find(GPS5_HOST, false) {
            if !has_export(&game_dir.join(&name), GPS5_HOME_EXPORT) {
                plan.refusals.push(format!("{name} is an older loader, which only finds mods in the game folder. Update it, then move it."));
            }
            plan.add(Kind::Host, format!("boot\\{GPS5_HOST}"), name);
        }
        // The loader's package puts MinHook's licence beside its DLL.
        if let Some(name) = find("LICENSE.txt", false).filter(|name| has_export(&game_dir.join(name), b"MinHook - ")) {
            plan.add(Kind::Package, format!("{FROM_GAME}\\{name}"), name);
        }
        refuse_vortex_files(game_dir, &mut plan);
        return Ok(plan);
    }
    let bepinex5 = runs_bepinex5(game_dir);

    for name in ["Modstoke", "OpenACAI", "BepInEx", "dotnet"] {
        if let Some(name) = find(name, true) {
            plan.add(Kind::Modstoke, name.clone(), name);
        }
    }
    if let Some(name) = find("winhttp.dll", false) {
        if is_native_host(&game_dir.join(&name)) {
            plan.add(Kind::Host, format!("boot\\{name}"), name);
            if let Some(name) = find(".doorstop_version", false) {
                plan.add(Kind::Host, format!("boot\\{name}"), name);
            }
        } else if is_older_host(&game_dir.join(&name)) {
            plan.refusals.push(format!(
                "{name} is an older Modstoke Native Host, which can't start the game from a home. Update Modstoke \
                 Loader, then move it."
            ));
        } else if bepinex5 {
            // UnityDoorstop, which Modstoke's Native Host stands in for. Kept so move-out can put it back.
            for name in [Some(name), find(".doorstop_version", false), find("doorstop_config.ini", false)].into_iter().flatten() {
                plan.add(Kind::Package, format!("{FROM_GAME}\\{name}"), name);
            }
        } else {
            plan.refusals.push(format!(
                "{name} belongs to another loader. Windows loads a winhttp.dll in the game folder before any other, \
                 so Modstoke can't start from a home while it is there."
            ));
        }
    }
    if let Some(name) = find("doorstop_config.ini", false).filter(|name| !plan.has(name)) {
        if is_our_config(&game_dir.join(&name)) {
            plan.add(Kind::Config, format!("boot\\{name}"), name);
        } else {
            plan.left.push(format!("{name} (another loader's; it does nothing without its winhttp.dll)"));
        }
    }
    // Modstoke runs RedLoader mods from the home, so RedLoader's folders come along.
    for (name, dir) in [("Mods", true), ("Libs", true), ("UserData", true), ("_Redloader", true), ("Scripts", true), ("boot.txt", false)] {
        if let Some(name) = find(name, dir) {
            plan.add(Kind::RedLoader, name.clone(), name);
        }
    }

    // Files Modstoke's package put beside those, if they are still as it installed them, and Modstoke's leftovers.
    let listed = package_files(&[Some(game_dir), home].into_iter().flatten().collect::<Vec<_>>());
    let as_installed = |relative: &str| {
        listed.iter().find(|(path, _)| path.eq_ignore_ascii_case(relative)).map(|(_, hash)| {
            sha256(&game_dir.join(relative)).is_some_and(|actual| actual == *hash)
        })
    };
    for (name, is_dir) in &entries {
        if plan.has(name) {
            continue;
        }
        if !is_dir {
            match as_installed(name) {
                Some(true) => plan.add(Kind::Package, format!("{FROM_GAME}\\{name}"), name.clone()),
                Some(false) => plan.left.push(format!("{name} (Modstoke installed it, but it has changed since)")),
                None if is_leftover(name) => plan.add(Kind::Leftover, format!("{FROM_GAME}\\{name}"), name.clone()),
                None => {}
            }
            continue;
        }
        let prefix = format!("{name}\\").to_lowercase();
        if !listed.iter().any(|(path, _)| path.to_lowercase().starts_with(&prefix)) {
            continue;
        }
        let (mut other, mut changed) = (0, 0);
        let _ = walk(&game_dir.join(name), &mut |path, _| {
            let relative = path.strip_prefix(game_dir).map(|p| p.to_string_lossy().into_owned()).unwrap_or_default();
            match as_installed(&relative) {
                Some(true) => {}
                Some(false) => changed += 1,
                None => other += 1,
            }
        });
        if other + changed == 0 {
            plan.add(Kind::Package, format!("{FROM_GAME}\\{name}"), name.clone());
        } else {
            plan.left.push(format!("{name}\\ ({changed} changed since Modstoke installed them, {other} not Modstoke's)"));
        }
    }

    refuse_vortex_files(game_dir, &mut plan);
    Ok(plan)
}

// Vortex keeps its own record of what it deployed and its backups of what it replaced; moving either behind its back
// shows up in Vortex as files changed outside it.
fn refuse_vortex_files(game_dir: &Path, plan: &mut Plan) {
    let deployed = vortex_files(game_dir);
    for item in &plan.items {
        let mut hits: Vec<&String> = deployed.iter().filter(|path| inside(Path::new(path), Path::new(&item.game))).collect();
        let mut backups = Vec::new();
        if game_dir.join(&item.game).is_dir() {
            let _ = walk(&game_dir.join(&item.game), &mut |file, _| {
                if file.file_name().is_some_and(|name| is_vortex(&name.to_string_lossy())) {
                    backups.push(file.strip_prefix(game_dir).unwrap_or(file).to_string_lossy().into_owned());
                }
            });
        }
        hits.extend(backups.iter());
        if let Some(first) = hits.first() {
            plan.refusals.push(format!(
                "{}: Vortex put {} file(s) here ({first}); purge this game in Vortex first",
                item.game,
                hits.len()
            ));
        }
    }
}

fn tally(path: &Path) -> io::Result<(u64, u64)> {
    if !path.is_dir() {
        return Ok((1, fs::metadata(path)?.len()));
    }
    let (mut files, mut bytes) = (0, 0);
    walk(path, &mut |_, size| {
        files += 1;
        bytes += size;
    })?;
    Ok((files, bytes))
}

fn copy_tree(from: &Path, to: &Path) -> io::Result<()> {
    if !from.is_dir() {
        return fs::copy(from, to).map(|_| ());
    }
    fs::create_dir_all(to)?;
    for entry in fs::read_dir(from)? {
        let entry = entry?;
        copy_tree(&entry.path(), &to.join(entry.file_name()))?;
    }
    Ok(())
}

fn remove(path: &Path) -> io::Result<()> {
    if path.is_dir() { fs::remove_dir_all(path) } else { fs::remove_file(path) }
}

// A virus scanner or search indexer often holds a file it has just seen for a moment; a rename then fails with access
// denied (5) or a sharing violation (32), and a short wait gets past it.
fn rename_patiently(from: &Path, to: &Path) -> io::Result<()> {
    let mut tries = 0;
    loop {
        match fs::rename(from, to) {
            Err(error) if matches!(error.raw_os_error(), Some(5 | 32)) && tries < 10 => {
                tries += 1;
                std::thread::sleep(std::time::Duration::from_millis(300));
            }
            result => return result,
        }
    }
}

fn move_path(from: &Path, to: &Path) -> Result<(), String> {
    if let Some(parent) = to.parent() {
        fs::create_dir_all(parent).map_err(|error| format!("{}: {error}", parent.display()))?;
    }
    match rename_patiently(from, to) {
        Ok(()) => Ok(()),
        Err(error) if error.raw_os_error() == Some(OTHER_DRIVE) => {
            let copied = copy_tree(from, to).and_then(|()| Ok((tally(from)?, tally(to)?)));
            match copied {
                Ok((original, copy)) if original == copy => {
                    remove(from).map_err(|error| format!("{} was copied but not removed: {error}", from.display()))
                }
                Ok((original, copy)) => {
                    let _ = remove(to);
                    Err(format!(
                        "the copy of {} came out at {} files, {} bytes against {} files, {} bytes; the original is kept",
                        from.display(), copy.0, copy.1, original.0, original.1
                    ))
                }
                Err(error) => {
                    let _ = remove(to);
                    Err(format!("{} could not be copied to {}: {error}; the original is kept", from.display(), to.display()))
                }
            }
        }
        Err(error) => Err(format!("{} could not be moved to {}: {error}", from.display(), to.display())),
    }
}

/// Points the relative paths in a doorstop_config.ini at the right folder: one level up once it sits in the home's
/// boot\, back again in the game folder. Absolute paths are left alone.
fn shift_config(text: &str, into_home: bool) -> String {
    // Only the path text changes, so a shift there and back gives the same bytes, line endings and spacing included.
    text.split_inclusive('\n')
        .map(|line| {
            let Some(equals) = line.find('=') else { return line.to_string() };
            let key = line[..equals].trim();
            let rest = &line[equals + 1..];
            let start = equals + 1 + (rest.len() - rest.trim_start().len());
            let value = line[start..].trim_end();
            let relative = !value.is_empty() && !value.contains(':') && !Path::new(value).has_root();
            if !relative || !CONFIG_PATHS.iter().any(|known| key.eq_ignore_ascii_case(known)) {
                return line.to_string();
            }
            if into_home {
                return format!("{}..\\{}", &line[..start], &line[start..]);
            }
            match value.starts_with("..\\") || value.starts_with("../") {
                true => format!("{}{}", &line[..start], &line[start + 3..]),
                false => line.to_string(),
            }
        })
        .collect()
}

fn read_text(path: &Path) -> Result<String, String> {
    fs::read_to_string(path).map_err(|error| format!("{}: {error}", path.display()))
}

// The game's own config is kept as it was beside the shifted copy, so a move-out can put back the very file.
fn config_in(moved: &Path) -> Result<(), String> {
    let original = moved.with_extension("ini.game");
    fs::copy(moved, &original).map_err(|error| format!("{}: {error}", original.display()))?;
    fs::write(moved, shift_config(&read_text(moved)?, true)).map_err(|error| format!("{}: {error}", moved.display()))
}

fn config_out(from: &Path, to: &Path) -> Result<(), String> {
    let original = from.with_extension("ini.game");
    let current = read_text(from)?;
    if read_text(&original).is_ok_and(|text| shift_config(&text, true) == current) {
        move_path(&original, to)?;
        return remove(from).map_err(|error| format!("{}: {error}", from.display()));
    }
    // Changed in the home since the move (a Modstoke update, say): that version goes back.
    move_path(from, to)?;
    let _ = remove(&original);
    fs::write(to, shift_config(&current, false)).map_err(|error| format!("{}: {error}", to.display()))
}

/// What a move-in found and did. A plan with refusals, or a move that stopped part-way, carries its error here.
pub struct MoveIn {
    pub game_dir: PathBuf,
    pub exe: String,
    pub home: PathBuf,
    pub dry_run: bool,
    pub items: Vec<Item>,
    pub left: Vec<String>,
    pub refusals: Vec<String>,
    pub host_from_runner: Option<PathBuf>,
    pub new_config: bool,
    pub moved: usize,
    pub runner: Option<PathBuf>,
    pub error: Option<String>,
}

pub fn move_in(target: &Path, home: Option<PathBuf>, dry_run: bool) -> Result<MoveIn, String> {
    let (game_dir, exe) = locate_game(target)?;
    let home = match home {
        Some(home) => absolute(&home),
        None => default_home(&game_dir, &exe).ok_or("LOCALAPPDATA is not set; name a home with --home")?,
    };
    if inside(&home, &game_dir) {
        return Err(format!("the home can't be inside the game folder ({})", home.display()));
    }
    if let Some(record) = Record::read(&home)? {
        return Err(if same_dir(&record.game_dir, &game_dir) {
            format!("{} was already moved into {}; see `modstoke-run status --home \"{}\"`", game_dir.display(), home.display(), home.display())
        } else {
            format!("{} already holds the move from {}", home.display(), record.game_dir.display())
        });
    }
    let plan = plan(&game_dir, None)?;
    let bepinex5 = runs_bepinex5(&game_dir);
    let gps5 = is_gps5(&game_dir);
    let host_name = host_name(&game_dir);
    // Windows won't rename a folder while an exe in it runs, so the copy in Modstoke\Runtime can plan a move but not make it.
    if let Ok(me) = std::env::current_exe() {
        if !dry_run && plan.items.iter().any(|item| inside(&me, &game_dir.join(&item.game))) {
            return Err(format!(
                "this modstoke-run is inside the game folder that the move empties; copy it out first and run the copy, \
                 e.g. copy \"{}\" \"%TEMP%\"",
                me.display()
            ));
        }
    }
    refuse_if_running(&game_dir, &plan.items)?;
    let mut report = MoveIn {
        game_dir,
        exe,
        home,
        dry_run,
        items: plan.items,
        left: plan.left,
        refusals: plan.refusals,
        host_from_runner: None,
        new_config: false,
        moved: 0,
        runner: None,
        error: None,
    };
    if !report.refusals.is_empty() {
        report.error = Some("nothing was moved".into());
        return Ok(report);
    }
    let roots: &[&str] = match (gps5, bepinex5) {
        (true, _) => &[GPS5_MODS],
        (_, true) => &["BepInEx"],
        _ => &["Modstoke", "OpenACAI"],
    };
    let Some(runtime_root) = report
        .items
        .iter()
        .find(|item| roots.iter().any(|root| item.game.eq_ignore_ascii_case(root)))
        .map(|item| item.game.clone())
    else {
        return Err(format!("{} has no Modstoke install to move", report.game_dir.display()));
    };
    // A game folder whose Native Host went (a Vortex purge removes the winhttp.dll it once deployed, even after Modstoke
    // replaced it) gets the one this runner ships with, and a new boot config.
    if !report.items.iter().any(|item| item.kind == Kind::Host) {
        let packaged = std::env::current_exe().ok().and_then(|exe| Some(exe.parent()?.join("boot").join(host_name)));
        match packaged.filter(|host| has_export(host, if gps5 { GPS5_HOME_EXPORT } else { HOST_EXPORT })) {
            Some(host) => report.host_from_runner = Some(host),
            None => {
                report.error = Some(format!("{} has no {host_name} of ours, and none came with this runner", report.game_dir.display()));
                return Ok(report);
            }
        }
    }
    // Written from the .NET that moves along, so a folder without one stops here, before anything moves.
    let config = match report.items.iter().any(|item| item.kind == Kind::Config) {
        true => None,
        false if gps5 => None,
        false if bepinex5 => Some(mono_config()),
        false => match new_config(&report.game_dir, &runtime_root) {
            Ok(config) => Some(config),
            Err(error) => {
                report.error = Some(error);
                return Ok(report);
            }
        },
    };
    report.new_config = config.is_some();
    if let Some(item) = report.items.iter().find(|item| report.home.join(&item.home).exists()) {
        report.error = Some(format!("{} is already in the home; nothing was moved", report.home.join(&item.home).display()));
        return Ok(report);
    }
    if dry_run {
        return Ok(report);
    }

    let home = report.home.clone();
    fs::create_dir_all(&home).map_err(|error| format!("{}: {error}", home.display()))?;
    let record = Record { game_dir: report.game_dir.clone(), exe: report.exe.clone(), items: std::mem::take(&mut report.items) };
    let written = record.write(&home).map_err(|error| format!("{}: {error}", home.join(RECORD).display()));
    report.items = record.items;
    written?;
    for item in &report.items {
        let moved = move_path(&report.game_dir.join(&item.game), &home.join(&item.home))
            .and_then(|()| if item.kind == Kind::Config { config_in(&home.join(&item.home)) } else { Ok(()) });
        if let Err(error) = moved {
            report.error = Some(format!(
                "{error}\nStopped after {} of {} items. `modstoke-run move-out --home \"{}\"` puts back what moved.",
                report.moved,
                report.items.len(),
                home.display()
            ));
            return Ok(report);
        }
        report.moved += 1;
    }

    let finish = || -> Result<PathBuf, String> {
        let boot = home.join("boot");
        if let Some(host) = &report.host_from_runner {
            fs::create_dir_all(&boot)
                .and_then(|()| fs::copy(host, boot.join(host_name)).map(|_| ()))
                .map_err(|error| format!("{}: {error}", boot.join(host_name).display()))?;
        }
        if let Some(config) = &config {
            fs::write(boot.join("doorstop_config.ini"), config)
                .map_err(|error| format!("{}: {error}", boot.join("doorstop_config.ini").display()))?;
        }
        let runner = home.join("modstoke-run.exe");
        if let Ok(me) = std::env::current_exe() {
            if !same_dir(&me, &runner) {
                fs::copy(&me, &runner).map_err(|error| format!("{}: {error}", runner.display()))?;
            }
        }
        Ok(runner)
    };
    match finish() {
        Ok(runner) => report.runner = Some(runner),
        Err(error) => report.error = Some(error),
    }
    Ok(report)
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Back {
    Moved,
    AlreadyThere,
    Both,
    Neither,
}

impl Back {
    pub fn name(self) -> &'static str {
        match self {
            Back::Moved => "moved",
            Back::AlreadyThere => "already-there",
            Back::Both => "both",
            Back::Neither => "neither",
        }
    }
}

/// What a move-out put back, item by item in the order it went.
pub struct MoveOut {
    pub home: PathBuf,
    pub game_dir: PathBuf,
    pub dry_run: bool,
    pub items: Vec<(Item, Back)>,
    pub made_here: Vec<String>,
    pub error: Option<String>,
}

pub fn move_out(home: &Path, dry_run: bool) -> Result<MoveOut, String> {
    let record = Record::read(home)?.ok_or_else(|| format!("{} has no {RECORD}: nothing was moved into it", home.display()))?;
    refuse_if_running(&record.game_dir, &record.items)?;
    let mut report =
        MoveOut { home: home.to_path_buf(), game_dir: record.game_dir.clone(), dry_run, items: Vec::new(), made_here: Vec::new(), error: None };
    for item in record.items.into_iter().rev() {
        let (from, to) = (home.join(&item.home), record.game_dir.join(&item.game));
        let back = match (from.exists(), to.exists()) {
            (true, false) => {
                let moved = match (dry_run, item.kind) {
                    (true, _) => Ok(()),
                    (false, Kind::Config) => config_out(&from, &to),
                    (false, _) => move_path(&from, &to),
                };
                if let Err(error) = moved {
                    report.error = Some(error);
                    return Ok(report);
                }
                Back::Moved
            }
            (false, true) => Back::AlreadyThere,
            (true, true) => Back::Both,
            (false, false) => Back::Neither,
        };
        report.items.push((item, back));
    }
    if dry_run {
        return Ok(report);
    }
    let blocked = report.items.iter().filter(|(_, back)| *back == Back::Both).count();
    if blocked > 0 {
        let moved = report.items.iter().filter(|(_, back)| *back == Back::Moved).count();
        report.error = Some(format!("{moved} items moved back; {blocked} left because the game folder has its own copy"));
        return Ok(report);
    }
    for emptied in [FROM_GAME, "boot"] {
        let _ = fs::remove_dir(home.join(emptied));
    }
    if let Err(error) = fs::rename(home.join(RECORD), home.join(RECORD_DONE)) {
        report.error = Some(format!("{}: {error}", home.join(RECORD).display()));
        return Ok(report);
    }
    // What Modstoke wrote in the home after the move (logs, the boot.config copy, RedLoader folders made since) stays.
    report.made_here = fs::read_dir(home)
        .map(|entries| entries.filter_map(Result::ok).map(|entry| entry.file_name().to_string_lossy().into_owned()).collect())
        .unwrap_or_default();
    report.made_here.retain(|name| !name.eq_ignore_ascii_case(RECORD_DONE) && !name.eq_ignore_ascii_case("modstoke-run.exe"));
    Ok(report)
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Place {
    Home,
    Game,
    Both,
    Missing,
}

impl Place {
    pub fn name(self) -> &'static str {
        match self {
            Place::Home => "home",
            Place::Game => "game",
            Place::Both => "both",
            Place::Missing => "missing",
        }
    }
}

/// Where each moved item is now, and what of Modstoke's the game folder holds again.
pub struct Status {
    pub home: PathBuf,
    pub game_dir: PathBuf,
    pub exe: String,
    pub items: Vec<(Item, Place)>,
    pub check: Plan,
}

pub fn status(home: &Path) -> Result<Option<Status>, String> {
    let Some(record) = Record::read(home)? else { return Ok(None) };
    let items = record
        .items
        .into_iter()
        .map(|item| {
            let place = match (home.join(&item.home).exists(), record.game_dir.join(&item.game).exists()) {
                (true, false) => Place::Home,
                (false, true) => Place::Game,
                (true, true) => Place::Both,
                (false, false) => Place::Missing,
            };
            (item, place)
        })
        .collect();
    let check = plan(&record.game_dir, Some(home))?;
    Ok(Some(Status { home: home.to_path_buf(), game_dir: record.game_dir, exe: record.exe, items, check }))
}

pub fn from_game() -> &'static str {
    FROM_GAME
}
