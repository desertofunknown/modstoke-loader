// Checks the service's DualSense code against a real pad: what Windows reports for it, its firmware, whether the
// Bluetooth CRCs check out on its own reports, and with --trigger which Bluetooth output layout it takes (a light
// resistance on the right trigger, read back from the pad's trigger state, then freed again). Not shipped.
use modstoke_controllers::dualsense::{self, Input, Link, Output, Writer};
use modstoke_controllers::{hid, motion, trigger};

fn main() {
    let test_trigger = std::env::args().any(|arg| arg == "--trigger");
    let paths = hid::dualsense_paths();
    println!("{} DualSense interface(s)", paths.len());
    for path in paths {
        println!("\n{path}");
        let mut device = match hid::Device::open(&path) {
            Ok(device) => device,
            Err(error) => {
                println!("  can't open: {error:?}");
                continue;
            }
        };
        println!("  product {:04x}, {:?}, output report {} bytes", device.product, device.link, device.output_length);
        let calibration = device.feature(dualsense::FEATURE_CALIBRATION);
        println!("  calibration read: {}", calibration.as_ref().map_or("failed".into(), |r| format!("{} bytes, crc ok {}", r.len(), dualsense::feature_crc_ok(r, 41))));
        if let Some(report) = &calibration {
            println!("  calibration bytes {:02x?}", &report[..report.len().min(41)]);
            println!("  calibration {:?}", motion::calibration(report));
        }
        let firmware = device.feature(dualsense::FEATURE_FIRMWARE);
        let version = firmware.as_deref().and_then(dualsense::update_version);
        if let Some(report) = &firmware {
            let crc = device.link == Link::Usb || dualsense::feature_crc_ok(report, 64);
            println!("  firmware update version {:04x?}, crc ok {crc}", version);
        } else {
            println!("  firmware read failed");
        }
        let inputs = read(&mut device, 40, true);
        if let Some(last) = inputs.last() {
            println!("  last input: {last:?} actuated {}", last.actuated());
        }
        for input in inputs.iter().rev().take(5) {
            println!("  motion {:?}", input.motion);
        }
        if test_trigger && device.link == Link::Bluetooth {
            bluetooth_layout(&mut device, version);
        } else if test_trigger {
            let mut writer = Writer::new(Link::Usb, version);
            let output = Output { right: trigger::resistance(0, 2), ..Output::RESET };
            println!("  usb write ok {}", device.write(&writer.report(&output, false, device.output_length)));
            println!("  right trigger effect now {:?}", read(&mut device, 30, false).last().map(|i| i.right_effect));
            device.write(&writer.report(&Output::RESET, false, device.output_length));
        }
    }
}

fn read(device: &mut hid::Device, count: usize, show: bool) -> Vec<Input> {
    let mut inputs = Vec::new();
    let (mut crc_good, mut crc_bad) = (0, 0);
    // Byte 1 of each Bluetooth input report: a flag there says a report carries the mic's sound instead of the pad's state.
    let mut flags = std::collections::BTreeMap::<u8, u32>::new();
    let link = device.link;
    for _ in 0..count * 4 {
        if inputs.len() >= count || !device.start_read() {
            break;
        }
        unsafe { wait(device.read_event()) };
        match device.finish_read() {
            Ok(Some(report)) => {
                if show && inputs.is_empty() {
                    println!("  first report: id {:02x}, {} bytes", report[0], report.len());
                }
                if link == Link::Bluetooth && report[0] == 0x31 {
                    if dualsense::input_crc_ok(report) { crc_good += 1 } else { crc_bad += 1 }
                    *flags.entry(report[1]).or_default() += 1;
                }
                if let Some(input) = dualsense::parse(report, link) {
                    inputs.push(input);
                }
            }
            Ok(None) => {}
            Err(hid::Gone) => break,
        }
    }
    if show && link == Link::Bluetooth {
        println!("  input crc: {crc_good} good, {crc_bad} bad; byte 1 values {flags:02x?}");
    }
    inputs
}

unsafe fn wait(event: *mut std::ffi::c_void) {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn WaitForSingleObject(handle: *mut std::ffi::c_void, milliseconds: u32) -> u32;
    }
    unsafe { WaitForSingleObject(event, 500) };
}

// The Linux driver puts the block after a sequence byte and a tag; SDL straight after a 0x02. Whichever the pad takes
// shows in its own report of the right trigger's effect.
fn bluetooth_layout(device: &mut hid::Device, version: Option<u16>) {
    let mut writer = Writer::new(Link::Bluetooth, version);
    let output = Output { right: trigger::resistance(0, 2), ..Output::RESET };
    let linux = writer.report(&output, false, device.output_length);
    println!("  linux layout write ok {}", device.write(&linux));
    let effect = read(device, 30, false).last().map(|i| i.right_effect);
    println!("  right trigger effect after linux layout: {effect:?}");
    if effect != Some(1) {
        let mut sdl = vec![0u8; linux.len()];
        sdl[0] = 0x31;
        sdl[1] = 0x02;
        sdl[2..49].copy_from_slice(&linux[3..50]);
        let crc = dualsense::crc32(0xA2, &sdl[..74]);
        sdl[74..78].copy_from_slice(&crc.to_le_bytes());
        println!("  sdl layout write ok {}", device.write(&sdl));
        println!("  right trigger effect after sdl layout: {:?}", read(device, 30, false).last().map(|i| i.right_effect));
    }
    device.write(&writer.report(&Output::RESET, false, device.output_length));
    println!("  right trigger effect after reset: {:?}", read(device, 30, false).last().map(|i| i.right_effect));
}
