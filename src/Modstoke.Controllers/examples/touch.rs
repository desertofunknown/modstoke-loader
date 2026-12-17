// Tries the touchpad gestures through guided steps, straight from the HID reports (the service isn't involved and
// nothing is written to the pad). Every stroke prints its fingers, time and travel and what the gesture reader made of
// it, so its limits can be tuned to a real thumb. Not shipped.
use modstoke_controllers::dualsense::{self, Link};
use modstoke_controllers::hid;
use modstoke_controllers::touch::{Gestures, Point, gesture};
use std::io::Write;
use std::time::{Duration, Instant};

const STEPS: [(&str, &str); 7] = [
    ("Swipe UP with your thumb, three times, as you would in a game", "up"),
    ("Swipe DOWN, three times", "down"),
    ("Swipe LEFT, three times", "left"),
    ("Swipe RIGHT, three times", "right"),
    ("TAP the touchpad with TWO fingers at once, a little apart, three times", "tap"),
    ("Rest your thumb on the touchpad and move it around slowly (this should do nothing)", "nothing"),
    ("CLICK the touchpad down a few times, and swipe while it's clicked (this should do nothing)", "nothing"),
];
const STEP_SECONDS: u64 = 9;

fn main() {
    let Some(path) = hid::dualsense_paths().into_iter().next() else {
        println!("no DualSense found");
        return;
    };
    let mut device = match hid::Device::open(&path) {
        Ok(device) => device,
        Err(error) => {
            println!("can't open the pad: {error:?}");
            return;
        }
    };
    let link = device.link;
    println!("Touchpad gestures: pad on {link:?}. Press any button on the controller to start.");
    let waited = Instant::now();
    loop {
        if read(&mut device, link).is_some_and(|input| input.actuated()) {
            break;
        }
        if waited.elapsed() > Duration::from_secs(600) {
            println!("no button pressed in time");
            return;
        }
    }
    let clock = Instant::now();
    let mut gestures = Gestures::default();
    let mut tally = Vec::new();
    for (step, want) in STEPS {
        println!("\n>>> {step}");
        print!("    go in 2...");
        std::io::stdout().flush().ok();
        let start = Instant::now();
        while start.elapsed() < Duration::from_secs(2) {
            // Kept fed, so a finger lifting now ends its stroke here rather than in the next step.
            if let Some(input) = read(&mut device, link).filter(|input| input.full) {
                let clicked = input.buttons & dualsense::TOUCHPAD_CLICK != 0;
                gestures.feed(&input.points, clicked, clock.elapsed().as_millis() as u64);
            }
        }
        println!(" go ({STEP_SECONDS} seconds)");
        let mut seen = Vec::new();
        let mut stroke: Option<Stroke> = None;
        let start = Instant::now();
        while start.elapsed() < Duration::from_secs(STEP_SECONDS) {
            let Some(input) = read(&mut device, link) else { continue };
            if !input.full {
                println!("    (short reports: no touch data on this link)");
                continue;
            }
            let now = clock.elapsed().as_millis() as u64;
            let clicked = input.buttons & dualsense::TOUCHPAD_CLICK != 0;
            let result = gestures.feed(&input.points, clicked, now);
            stroke = follow(stroke, &input.points, clicked, now);
            if let Some(done) = stroke.as_ref().filter(|stroke| stroke.lifted) {
                let name = result.map_or("nothing", name);
                println!(
                    "    {} finger{}, {} ms, across {:+}, down {:+}{} -> {name}",
                    done.fingers,
                    if done.fingers == 1 { "" } else { "s" },
                    done.end - done.start,
                    done.to.0 as i32 - done.from.0 as i32,
                    done.to.1 as i32 - done.from.1 as i32,
                    if done.clicked { ", clicked" } else { "" },
                );
                seen.push(name);
                stroke = None;
            }
        }
        let hits = seen.iter().filter(|&&name| name == want).count();
        let other = seen.iter().filter(|&&name| name != want && name != "nothing").count();
        tally.push((want, hits, other, seen.len()));
    }
    println!("\nSummary (wanted: read as wanted, read as another gesture, strokes):");
    for (want, hits, other, strokes) in tally {
        println!("    {want:8} {hits} right, {other} wrong, {strokes} strokes");
    }
}

// The demo's own view of a stroke, for printing: the first finger's travel, the most fingers down, and whether it
// clicked.
struct Stroke {
    start: u64,
    end: u64,
    id: u8,
    from: (u16, u16),
    to: (u16, u16),
    fingers: usize,
    clicked: bool,
    lifted: bool,
}

fn follow(stroke: Option<Stroke>, points: &[Point; 2], clicked: bool, now: u64) -> Option<Stroke> {
    let down: Vec<&Point> = points.iter().filter(|point| point.down).collect();
    match stroke {
        None => down.first().map(|first| Stroke {
            start: now,
            end: now,
            id: first.id,
            from: (first.x, first.y),
            to: (first.x, first.y),
            fingers: down.len(),
            clicked,
            lifted: false,
        }),
        Some(mut stroke) => {
            if let Some(first) = down.iter().find(|point| point.id == stroke.id) {
                stroke.to = (first.x, first.y);
            }
            stroke.fingers = stroke.fingers.max(down.len());
            stroke.clicked |= clicked;
            stroke.end = now;
            stroke.lifted = down.is_empty();
            Some(stroke)
        }
    }
}

fn name(found: u32) -> &'static str {
    match found {
        gesture::SWIPE_UP => "up",
        gesture::SWIPE_DOWN => "down",
        gesture::SWIPE_LEFT => "left",
        gesture::SWIPE_RIGHT => "right",
        gesture::TWO_FINGER_TAP => "tap",
        _ => "?",
    }
}

fn read(device: &mut hid::Device, link: Link) -> Option<dualsense::Input> {
    if !device.start_read() {
        return None;
    }
    unsafe { wait(device.read_event()) };
    match device.finish_read() {
        Ok(Some(report)) => dualsense::parse(report, link),
        _ => None,
    }
}

unsafe fn wait(event: *mut std::ffi::c_void) {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn WaitForSingleObject(handle: *mut std::ffi::c_void, milliseconds: u32) -> u32;
    }
    unsafe { WaitForSingleObject(event, 100) };
}
