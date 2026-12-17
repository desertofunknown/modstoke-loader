// Tries the coils over Bluetooth before the service streams to them. Output report 0x32 (32 frames of 3 kHz sound each
// 10.67 ms) goes through the service's own HID writes, paced by a high-resolution timer, and what was felt is asked on
// the pad after each step. Prints how long the writes took, how late reports went and the pad's input rate alone and
// during the stream; with a path, every write also goes to a CSV. Nothing is saved to the pad. Not shipped.
// Usage: bthaptics [<out.csv>]
use modstoke_controllers::dualsense::{self, BT_HAPTIC_FRAMES, BT_HAPTIC_RATE, Input, Link, Output, Writer};
use modstoke_controllers::{hid, trigger};
use std::f32::consts::TAU;
use std::ffi::c_void;
use std::fs::File;
use std::io::Write;
use std::time::{Duration, Instant};

type Handle = *mut c_void;
type Sound<'a> = &'a dyn Fn(f32) -> (f32, f32);
type State<'a> = &'a dyn Fn(f32) -> Output;

const PERIOD: Duration = Duration::from_nanos(1_000_000_000 * BT_HAPTIC_FRAMES as u64 / BT_HAPTIC_RATE as u64);
const SQUARE: u32 = 0x10;
const CROSS: u32 = 0x20;
const CIRCLE: u32 = 0x40;
const TRIANGLE: u32 = 0x80;
// CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS
const HIGH_RESOLUTION: u32 = 0x2;
const TIMER_ACCESS: u32 = 0x1F_0003;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateWaitableTimerExW(attributes: *const c_void, name: *const u16, flags: u32, access: u32) -> Handle;
    fn SetWaitableTimer(timer: Handle, due: *const i64, period: i32, routine: *const c_void, argument: *const c_void, resume: i32) -> i32;
    fn WaitForMultipleObjects(count: u32, handles: *const Handle, all: i32, milliseconds: u32) -> u32;
}

struct Step<'a> {
    title: &'a str,
    name: &'a str,
    seconds: f32,
    sound: Sound<'a>,
    state: Option<State<'a>>,
    question: &'a str,
    answers: &'a [(u32, &'static str)],
}

fn main() {
    let csv = std::env::args().nth(1).map(|path| File::create(path).expect("can't write the csv"));
    println!("Bluetooth haptics test. Nothing is saved to the pad, and its rumble goes back to normal at the end.");
    let Some(device) = find_bluetooth() else {
        println!("no DualSense came on Bluetooth within 3 minutes");
        return;
    };
    // Reading the calibration switches a Bluetooth pad to its full reports.
    let full = device.feature(dualsense::FEATURE_CALIBRATION).is_some();
    let version = device.feature(dualsense::FEATURE_FIRMWARE).as_deref().and_then(dualsense::update_version);
    println!(
        "pad {:04x} on Bluetooth, firmware update version {version:04x?}, output report {} bytes{}",
        device.product,
        device.output_length,
        if full { "" } else { ", calibration read failed" }
    );
    if device.output_length != 547 {
        println!("  (547 expected: the longest Bluetooth output report)");
    }
    let mut timer = unsafe { CreateWaitableTimerExW(std::ptr::null(), std::ptr::null(), HIGH_RESOLUTION, TIMER_ACCESS) };
    if timer.is_null() {
        println!("  no high-resolution timer here: reports are paced to about a millisecond");
        timer = unsafe { CreateWaitableTimerExW(std::ptr::null(), std::ptr::null(), 0, TIMER_ACCESS) };
    }
    let mut pad = Pad { device, writer: Writer::new(Link::Bluetooth, version), clock: Instant::now(), timer, counter: 0, input: Input::default(), csv };
    if let Some(csv) = &mut pad.csv {
        writeln!(csv, "step,kind,number,late_ms,write_ms,ok").ok();
    }
    println!();
    if pad.ask("Hold the controller as you play. Ready?", &[(CROSS, "go")]) != "go" {
        return;
    }
    let alone = pad.run("alone", 3.0, None, None);
    println!("  the pad alone: {}", alone.input_line());
    // Rumble off, so the coils take the stream, and the motors at full power in case a program left them reduced.
    let mut setup = pad.writer.report(&Output { audio: true, ..Output::RESET }, false, pad.device.output_length);
    setup[4] |= 0x40;
    setup[39] = 0;
    let crc = dualsense::crc32(0xA2, &setup[..74]);
    setup[74..78].copy_from_slice(&crc.to_le_bytes());
    if !pad.device.write(&setup) {
        println!("  the setup report didn't go: the steps may be felt as nothing");
    }

    let hum = |t: f32| 0.8 * (TAU * 150.0 * t).sin();
    // A coil click: 190 Hz dying away in a few milliseconds, eight a second.
    let click = |t: f32| {
        let since = t % 0.125;
        (-since / 0.006).exp() * (TAU * 190.0 * since).sin()
    };
    let trigger_flips = |t: f32| Output {
        audio: true,
        right: if ((t / 1.5) as u32).is_multiple_of(2) { trigger::resistance(0, 6) } else { trigger::EFFECT_OFF },
        ..Output::RESET
    };
    let grips: &[(u32, &str)] = &[(SQUARE, "left grip"), (CIRCLE, "right grip"), (CROSS, "both grips"), (TRIANGLE, "nothing")];
    let steps = [
        Step {
            title: "1. A 150 Hz hum in the LEFT grip for 3 seconds",
            name: "left hum",
            seconds: 3.0,
            sound: &|t| (hum(t), 0.0),
            state: None,
            question: "Where did you feel it?",
            answers: grips,
        },
        Step {
            title: "2. The same hum in the RIGHT grip",
            name: "right hum",
            seconds: 3.0,
            sound: &|t| (0.0, hum(t)),
            state: None,
            question: "Where did you feel it?",
            answers: grips,
        },
        Step {
            title: "3. Clicks in both grips, eight a second",
            name: "clicks",
            seconds: 3.0,
            sound: &|t| (click(t), click(t)),
            state: None,
            question: "How did they feel?",
            answers: &[(CROSS, "sharp clicks"), (CIRCLE, "soft or smeared"), (TRIANGLE, "nothing")],
        },
        Step {
            title: "4. Pull and HOLD R2: both grips hum while R2 goes stiff, loose, stiff (1.5 s each)",
            name: "hum + trigger",
            seconds: 4.5,
            sound: &|t| (hum(t), hum(t)),
            state: Some(&trigger_flips),
            question: "What did you feel?",
            answers: &[(CROSS, "the hum and R2 changing"), (SQUARE, "only the hum"), (CIRCLE, "only R2 changing"), (TRIANGLE, "neither")],
        },
    ];
    let mut results = vec![("the pad alone", alone, "-")];
    for step in &steps {
        println!("\n>>> {}", step.title);
        pad.run("", 1.5, None, None);
        let stats = pad.run(step.name, step.seconds, Some(step.sound), step.state);
        println!("    {}", stats.line());
        if step.state.is_some() {
            let effects: Vec<&str> = stats.right_effects.iter().map(|&e| if e == 0 { "loose" } else { "stiff" }).collect();
            println!("    R2 as the pad reported it: {}", effects.join(", "));
            pad.state(&Output { audio: true, ..Output::RESET });
        }
        if stats.gone {
            println!("    the pad dropped out");
            return;
        }
        let answer = pad.ask(step.question, step.answers);
        results.push((step.name, stats, answer));
    }

    println!("\n>>> 5. After the stream, the pad's ordinary rumble for half a second");
    pad.run("", 1.5, None, None);
    pad.state(&Output { low: 160, high: 160, ..Output::RESET });
    pad.run("rumble", 0.6, None, None);
    pad.state(&Output::RESET);
    let rumble = pad.ask("Did you feel the rumble?", &[(CROSS, "yes"), (TRIANGLE, "no")]);

    println!("\nSummary");
    for (name, stats, answer) in &results {
        if stats.sent == 0 {
            println!("  {name:14} {}", stats.input_line());
        } else {
            println!("  {name:14} felt: {answer}\n  {:14} {}", "", stats.line());
        }
    }
    println!("  {:14} felt: {rumble}", "rumble after");
    if results.iter().skip(1).all(|(_, _, answer)| answer.contains("nothing") || *answer == "neither") {
        println!("\nNothing at all: Steam Input or another pad program writing rumble to the pad takes the coils back. Close them and run again.");
    }
}

// The first DualSense on Bluetooth, waiting for one while the pad is on its cable.
fn find_bluetooth() -> Option<hid::Device> {
    let waited = Instant::now();
    let mut told = false;
    while waited.elapsed() < Duration::from_secs(180) {
        for path in hid::dualsense_paths() {
            match hid::Device::open(&path) {
                Ok(device) if device.link == Link::Bluetooth => return Some(device),
                Ok(_) if !told => {
                    println!("The pad is on its USB cable. Unplug the cable; if it doesn't come back on Bluetooth by itself, press the PS button.");
                    told = true;
                }
                _ => {}
            }
        }
        std::thread::sleep(Duration::from_millis(500));
    }
    None
}

struct Pad {
    device: hid::Device,
    writer: Writer,
    clock: Instant,
    timer: Handle,
    counter: u8,
    input: Input,
    csv: Option<File>,
}

#[derive(Default)]
struct Stats {
    seconds: f64,
    sent: u32,
    failed: u32,
    write_ms: Vec<f64>,
    late_ms: Vec<f64>,
    inputs: u32,
    bad_crc: u32,
    gap_ms: f64,
    /// The right trigger's effect each time the pad reported a new one.
    right_effects: Vec<u8>,
    gone: bool,
}

impl Pad {
    fn ms(&self) -> u64 {
        self.clock.elapsed().as_millis() as u64
    }

    /// Sends a state report and waits for it.
    fn state(&mut self, output: &Output) -> bool {
        let report = self.writer.report(output, false, self.device.output_length);
        self.device.write(&report)
    }

    /// Reads the pad for `seconds` and, with `sound` (left and right at a time in seconds, -1 to 1), streams it. `state`
    /// is sent whenever it changes, between the haptics reports.
    fn run(&mut self, step: &str, seconds: f32, sound: Option<Sound>, state: Option<State>) -> Stats {
        let mut stats = Stats::default();
        let link = self.device.link;
        let start = Instant::now();
        let end = start + Duration::from_secs_f32(seconds);
        let mut next = 0u32;
        let mut sending: Option<(Instant, &str, u32, f64)> = None;
        let mut sent_state = None;
        let mut last_input = start;
        stats.gone = !self.device.start_read();
        while !stats.gone {
            let now = Instant::now();
            if let Some((began, kind, number, late)) = sending {
                match self.device.poll_write(self.ms()) {
                    hid::WriteState::Sending => {}
                    hid::WriteState::Done(ok) => {
                        let took = (now - began).as_secs_f64() * 1000.0;
                        if ok { stats.write_ms.push(took) } else { stats.failed += 1 }
                        if let Some(csv) = &mut self.csv {
                            writeln!(csv, "{step},{kind},{number},{late:.3},{took:.3},{ok}").ok();
                        }
                        sending = None;
                    }
                    hid::WriteState::Idle => sending = None,
                    hid::WriteState::Stuck => stats.gone = true,
                }
            }
            loop {
                match self.device.finish_read() {
                    Ok(Some(report)) => {
                        let crc = dualsense::bluetooth_crc(report);
                        let input = dualsense::parse(report, link).filter(|_| crc != Some(false));
                        stats.inputs += 1;
                        stats.bad_crc += (crc == Some(false)) as u32;
                        if let Some(input) = input {
                            if input.full && stats.right_effects.last() != Some(&input.right_effect) {
                                stats.right_effects.push(input.right_effect);
                            }
                            self.input = input;
                        }
                        let at = Instant::now();
                        stats.gap_ms = stats.gap_ms.max((at - last_input).as_secs_f64() * 1000.0);
                        last_input = at;
                        if !self.device.start_read() {
                            stats.gone = true;
                            break;
                        }
                    }
                    Ok(None) => break,
                    Err(_) => {
                        stats.gone = true;
                        break;
                    }
                }
            }
            if stats.gone || now >= end && sending.is_none() {
                break;
            }
            let due = start + PERIOD * next;
            if sending.is_none() && now < end {
                if let Some(sound) = sound
                    && now >= due
                {
                    let frames = std::array::from_fn(|k| {
                        let (left, right) = sound((next as usize * BT_HAPTIC_FRAMES + k) as f32 / BT_HAPTIC_RATE as f32);
                        [level(left), level(right)]
                    });
                    let report = self.writer.haptics(&frames, self.counter, self.device.output_length);
                    self.counter = self.counter.wrapping_add(1);
                    let late = (now - due).as_secs_f64() * 1000.0;
                    if self.device.start_write(&report, self.ms()) {
                        sending = Some((now, "haptics", next, late));
                        stats.sent += 1;
                        stats.late_ms.push(late);
                    } else {
                        stats.failed += 1;
                    }
                    next += 1;
                    continue;
                }
                if let Some(state) = state {
                    let wanted = state((now - start).as_secs_f32());
                    if sent_state != Some(wanted) {
                        let report = self.writer.report(&wanted, false, self.device.output_length);
                        if self.device.start_write(&report, self.ms()) {
                            sending = Some((now, "state", 0, 0.0));
                            sent_state = Some(wanted);
                        }
                    }
                }
            }
            // Wait for an input report, the write ending, or the next haptics report's time.
            let wake = if sending.is_some() {
                now + Duration::from_millis(20)
            } else if sound.is_some() && now < end {
                start + PERIOD * next
            } else {
                (now + Duration::from_millis(20)).min(end)
            };
            let wait = wake.saturating_duration_since(Instant::now());
            if wait.is_zero() {
                continue;
            }
            let mut handles = vec![self.device.read_event()];
            handles.extend(self.device.write_event());
            let relative = -((wait.as_nanos() / 100).max(1) as i64);
            if unsafe { SetWaitableTimer(self.timer, &relative, 0, std::ptr::null(), std::ptr::null(), 0) } != 0 {
                handles.push(self.timer);
            }
            unsafe { WaitForMultipleObjects(handles.len() as u32, handles.as_ptr(), 0, wait.as_millis() as u32 + 2) };
        }
        stats.seconds = start.elapsed().as_secs_f64();
        stats
    }

    /// Waits for one of the face buttons in `answers`, pressed after all of them were let go.
    fn ask(&mut self, question: &str, answers: &[(u32, &'static str)]) -> &'static str {
        let names: Vec<String> = answers.iter().map(|&(button, answer)| format!("{} = {answer}", button_name(button))).collect();
        println!("    {question} Press {}.", names.join(", "));
        let buttons = answers.iter().fold(0, |all, &(button, _)| all | button);
        let waited = Instant::now();
        let mut released = false;
        while waited.elapsed() < Duration::from_secs(180) {
            if self.run("", 0.05, None, None).gone {
                return "pad gone";
            }
            let down = self.input.buttons & buttons;
            if down == 0 {
                released = true;
            } else if released && let Some(&(_, answer)) = answers.iter().find(|&&(button, _)| down & button != 0) {
                println!("    -> {answer}");
                return answer;
            }
        }
        "no answer"
    }
}

impl Stats {
    fn input_line(&self) -> String {
        format!(
            "input {:.0} a second, longest gap {:.1} ms, bad CRC {}",
            self.inputs as f64 / self.seconds.max(0.001),
            self.gap_ms,
            self.bad_crc
        )
    }

    fn line(&self) -> String {
        format!(
            "{} reports, {} failed; write mean {:.2} ms, worst {:.2}; late mean {:.2} ms, worst {:.2}, over 5 ms {}; {}",
            self.sent,
            self.failed,
            mean(&self.write_ms),
            worst(&self.write_ms),
            mean(&self.late_ms),
            worst(&self.late_ms),
            self.late_ms.iter().filter(|&&late| late > 5.0).count(),
            self.input_line()
        )
    }
}

fn mean(values: &[f64]) -> f64 {
    if values.is_empty() { 0.0 } else { values.iter().sum::<f64>() / values.len() as f64 }
}

fn worst(values: &[f64]) -> f64 {
    values.iter().copied().fold(0.0, f64::max)
}

fn level(value: f32) -> i8 {
    (value.clamp(-1.0, 1.0) * 127.0).round() as i8
}

fn button_name(button: u32) -> &'static str {
    match button {
        SQUARE => "Square",
        CROSS => "Cross",
        CIRCLE => "Circle",
        _ => "Triangle",
    }
}
