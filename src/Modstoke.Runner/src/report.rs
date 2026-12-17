// Prints what move-in, move-out and status found: as lines for a person, or as one JSON object (--json) for Modstoke
// Manager, which shows the same plan before it moves anything.
use std::path::Path;

use crate::home::{Back, Item, Kind, MoveIn, MoveOut, Place, Status};

fn text(value: &str) -> String {
    let mut quoted = String::with_capacity(value.len() + 2);
    quoted.push('"');
    for character in value.chars() {
        match character {
            '"' => quoted.push_str("\\\""),
            '\\' => quoted.push_str("\\\\"),
            '\n' => quoted.push_str("\\n"),
            '\r' => quoted.push_str("\\r"),
            '\t' => quoted.push_str("\\t"),
            control if (control as u32) < 0x20 => quoted.push_str(&format!("\\u{:04x}", control as u32)),
            other => quoted.push(other),
        }
    }
    quoted.push('"');
    quoted
}

fn path(value: &Path) -> String {
    text(&value.to_string_lossy())
}

fn optional(value: Option<String>) -> String {
    value.unwrap_or_else(|| "null".into())
}

fn list(values: impl IntoIterator<Item = String>) -> String {
    format!("[{}]", values.into_iter().collect::<Vec<_>>().join(","))
}

fn item(item: &Item, extra: Option<(&str, &str)>) -> String {
    let extra = extra.map(|(key, value)| format!(",{}:{}", text(key), text(value))).unwrap_or_default();
    format!(
        "{{\"kind\":{},\"label\":{},\"game\":{},\"home\":{}{extra}}}",
        text(item.kind.name()),
        text(item.kind.label()),
        text(&item.game),
        text(&item.home)
    )
}

/// A command that failed before it had anything to report.
pub fn failure_json(command: &str, error: &str) {
    println!("{{\"command\":{},\"error\":{}}}", text(command), text(error));
}

// One line an item, except Modstoke's old logs and markers, which can run to hundreds.
fn print_items(items: &[Item]) {
    let leftovers: Vec<&Item> = items.iter().filter(|item| item.kind == Kind::Leftover).collect();
    for item in items.iter().filter(|item| item.kind != Kind::Leftover) {
        println!("  {:<13} {}  ->  {}", item.kind.label(), item.game, item.home);
    }
    if let Some(first) = leftovers.first() {
        println!(
            "  {:<13} {} old logs and markers ({}...)  ->  {}",
            Kind::Leftover.label(),
            leftovers.len(),
            first.game,
            crate::home::from_game()
        );
    }
}

pub fn move_in_text(report: &MoveIn) {
    let verb = if report.dry_run { "Would move from" } else { "Moving from" };
    println!("{verb} {} into {}:", report.game_dir.display(), report.home.display());
    print_items(&report.items);
    if let Some(host) = &report.host_from_runner {
        println!("  {:<13} {}  ->  boot\\winhttp.dll", Kind::Host.label(), host.display());
    }
    if report.new_config {
        println!("  {:<13} written new  ->  boot\\doorstop_config.ini", Kind::Config.label());
    }
    for left in &report.left {
        println!("  left in place: {left}");
    }
    for refusal in &report.refusals {
        eprintln!("  {refusal}");
    }
    if report.error.is_some() {
        return;
    }
    if report.dry_run {
        println!("Dry run: nothing was moved.");
        return;
    }
    println!("Moved {} items; the game folder holds nothing of Modstoke's now.", report.moved);
    if let Some(runner) = &report.runner {
        println!("Start the game with Modstoke:  \"{}\"", runner.display());
        println!("Steam's Play button with Modstoke (optional launch option):  \"{}\" %command%", runner.display());
        println!("Put everything back:  \"{}\" move-out", runner.display());
    }
}

pub fn move_in_json(report: &MoveIn) {
    println!(
        "{{\"command\":\"move-in\",\"dryRun\":{},\"game\":{},\"exe\":{},\"home\":{},\"items\":{},\"left\":{},\"refusals\":{},\
         \"hostFromRunner\":{},\"newConfig\":{},\"moved\":{},\"runner\":{},\"error\":{}}}",
        report.dry_run,
        path(&report.game_dir),
        text(&report.exe),
        path(&report.home),
        list(report.items.iter().map(|entry| item(entry, None))),
        list(report.left.iter().map(|left| text(left))),
        list(report.refusals.iter().map(|refusal| text(refusal))),
        optional(report.host_from_runner.as_deref().map(path)),
        report.new_config,
        report.moved,
        optional(report.runner.as_deref().map(path)),
        optional(report.error.as_deref().map(text)),
    );
}

pub fn move_out_text(report: &MoveOut) {
    let verb = if report.dry_run { "Would move from" } else { "Moving from" };
    println!("{verb} {} back into {}:", report.home.display(), report.game_dir.display());
    for (item, back) in &report.items {
        match back {
            Back::Moved => println!("  {:<13} {}", item.kind.label(), item.game),
            Back::AlreadyThere => println!("  already in the game folder: {}", item.game),
            Back::Both => println!("  in both places, left as it is: {}", item.game),
            Back::Neither => println!("  in neither place: {}", item.game),
        }
    }
    if report.dry_run {
        println!("Dry run: nothing was moved.");
        return;
    }
    if report.error.is_some() {
        return;
    }
    let moved = report.items.iter().filter(|(_, back)| *back == Back::Moved).count();
    println!("Moved back {moved} items.");
    if !report.made_here.is_empty() {
        println!("Left in the home, made there after the move: {}", report.made_here.join(", "));
    }
}

pub fn move_out_json(report: &MoveOut) {
    println!(
        "{{\"command\":\"move-out\",\"dryRun\":{},\"home\":{},\"game\":{},\"items\":{},\"madeHere\":{},\"error\":{}}}",
        report.dry_run,
        path(&report.home),
        path(&report.game_dir),
        list(report.items.iter().map(|(entry, back)| item(entry, Some(("back", back.name()))))),
        list(report.made_here.iter().map(|name| text(name))),
        optional(report.error.as_deref().map(text)),
    );
}

pub fn status_text(home: &Path, status: Option<&Status>) {
    let Some(status) = status else {
        println!("{} is not a Modstoke home: it has no {}.", home.display(), crate::home::RECORD);
        return;
    };
    println!("Home  {}", status.home.display());
    println!("Game  {}", status.game_dir.join(&status.exe).display());
    let mut leftovers_home = 0;
    for (item, place) in &status.items {
        if item.kind == Kind::Leftover && *place == Place::Home {
            leftovers_home += 1;
            continue;
        }
        let place = match place {
            Place::Home => "home",
            Place::Game => "GAME FOLDER",
            Place::Both => "BOTH",
            Place::Missing => "MISSING",
        };
        println!("  {place:<11} {:<13} {}", item.kind.label(), item.game);
    }
    if leftovers_home > 0 {
        println!("  {:<11} {:<13} {leftovers_home} old logs and markers", "home", Kind::Leftover.label());
    }
    let check = &status.check;
    if check.items.is_empty() && check.refusals.is_empty() && check.left.is_empty() {
        println!("The game folder holds nothing of Modstoke's.");
    }
    for item in &check.items {
        println!("  in the game folder again: {}", item.game);
    }
    for left in &check.left {
        println!("  still in the game folder: {left}");
    }
    for refusal in &check.refusals {
        println!("  {refusal}");
    }
}

pub fn status_json(home: &Path, status: Option<&Status>) {
    let Some(status) = status else {
        println!("{{\"command\":\"status\",\"home\":{},\"isHome\":false}}", path(home));
        return;
    };
    let check = &status.check;
    println!(
        "{{\"command\":\"status\",\"home\":{},\"isHome\":true,\"game\":{},\"exe\":{},\"items\":{},\
         \"gameFolder\":{{\"items\":{},\"left\":{},\"refusals\":{}}}}}",
        path(&status.home),
        path(&status.game_dir),
        text(&status.exe),
        list(status.items.iter().map(|(entry, place)| item(entry, Some(("place", place.name()))))),
        list(check.items.iter().map(|entry| item(entry, None))),
        list(check.left.iter().map(|left| text(left))),
        list(check.refusals.iter().map(|refusal| text(refusal))),
    );
}
