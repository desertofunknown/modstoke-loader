// Finding and talking to HID devices: the interface list from the configuration manager, then overlapped reads and
// writes on a shared handle, so the game's own input (and Steam, when it reads the same pad) keeps working beside us.
use crate::dualsense::{self, Link};
use crate::win::{self, Event, Handle, Overlapped};

#[repr(C)]
struct Guid {
    data1: u32,
    data2: u16,
    data3: u16,
    data4: [u8; 8],
}

#[repr(C)]
struct Attributes {
    size: u32,
    vendor: u16,
    product: u16,
    version: u16,
}

#[repr(C)]
struct Caps {
    usage: u16,
    usage_page: u16,
    input_length: u16,
    output_length: u16,
    feature_length: u16,
    reserved: [u16; 17],
    counts: [u16; 10],
}

#[link(name = "hid", kind = "raw-dylib")]
unsafe extern "system" {
    fn HidD_GetHidGuid(guid: *mut Guid);
    fn HidD_GetAttributes(device: Handle, attributes: *mut Attributes) -> u8;
    fn HidD_GetPreparsedData(device: Handle, data: *mut isize) -> u8;
    fn HidD_FreePreparsedData(data: isize) -> u8;
    fn HidP_GetCaps(data: isize, caps: *mut Caps) -> i32;
}

#[repr(C)]
struct DevPropKey {
    fmtid: Guid,
    pid: u32,
}

#[link(name = "cfgmgr32", kind = "raw-dylib")]
unsafe extern "system" {
    fn CM_Get_Device_Interface_List_SizeW(length: *mut u32, class: *const Guid, device: *const u16, flags: u32) -> u32;
    fn CM_Get_Device_Interface_ListW(class: *const Guid, device: *const u16, buffer: *mut u16, length: u32, flags: u32) -> u32;
    fn CM_Get_Device_Interface_PropertyW(interface: *const u16, key: *const DevPropKey, kind: *mut u32, buffer: *mut u8, size: *mut u32, flags: u32) -> u32;
    fn CM_Locate_DevNodeW(node: *mut u32, instance: *const u16, flags: u32) -> u32;
    fn CM_Get_DevNode_PropertyW(node: u32, key: *const DevPropKey, kind: *mut u32, buffer: *mut u8, size: *mut u32, flags: u32) -> u32;
}

const DEVPKEY_DEVICE_INSTANCE_ID: DevPropKey =
    DevPropKey { fmtid: Guid { data1: 0x78C3_4FC8, data2: 0x104A, data3: 0x4ACA, data4: [0x9E, 0xA4, 0x52, 0x4D, 0x52, 0x99, 0x6E, 0x57] }, pid: 256 };
const DEVPKEY_DEVICE_CONTAINER_ID: DevPropKey =
    DevPropKey { fmtid: Guid { data1: 0x8C7E_D206, data2: 0x3F8A, data3: 0x4827, data4: [0xB3, 0xAB, 0xAE, 0x9E, 0x1F, 0xAE, 0xFC, 0x6C] }, pid: 2 };

/// The container id Windows files all of a physical device's parts under (a DualSense's HID and audio devices share
/// one), from one of its interface paths.
pub fn container_id(path: &str) -> Option<[u8; 16]> {
    let interface = win::wide(path);
    let mut kind = 0u32;
    let mut instance = [0u16; 512];
    let mut size = (instance.len() * 2) as u32;
    let mut node = 0u32;
    let mut container = [0u8; 16];
    unsafe {
        if CM_Get_Device_Interface_PropertyW(interface.as_ptr(), &DEVPKEY_DEVICE_INSTANCE_ID, &mut kind, instance.as_mut_ptr() as *mut u8, &mut size, 0) != CR_SUCCESS
            || CM_Locate_DevNodeW(&mut node, instance.as_ptr(), 0) != CR_SUCCESS
        {
            return None;
        }
        size = 16;
        let found = CM_Get_DevNode_PropertyW(node, &DEVPKEY_DEVICE_CONTAINER_ID, &mut kind, container.as_mut_ptr(), &mut size, 0);
        (found == CR_SUCCESS && size == 16).then_some(container)
    }
}

const CR_SUCCESS: u32 = 0;
const CR_BUFFER_SMALL: u32 = 0x1A;
const HIDP_STATUS_SUCCESS: i32 = 0x0011_0000;
const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
const FILE_SHARE_READ_WRITE: u32 = 0x3;
const OPEN_EXISTING: u32 = 3;
const FILE_FLAG_OVERLAPPED: u32 = 0x4000_0000;
const INVALID_HANDLE: Handle = -1isize as Handle;
// HID_OUT_CTL_CODE(100), as hidapi sends it.
const IOCTL_HID_GET_FEATURE: u32 = 0x000B_0192;
const WRITE_TIMEOUT_MS: u32 = 250;
const FEATURE_TIMEOUT_MS: u32 = 250;
const CANCEL_WAIT_MS: u32 = 200;
// The longest output report the service builds (Bluetooth's), whatever the device's caps say.
const MAX_OUTPUT: usize = 128;

/// The paths of the DualSense pads present now, lower-cased.
pub fn dualsense_paths() -> Vec<String> {
    let mut guid = Guid { data1: 0, data2: 0, data3: 0, data4: [0; 8] };
    unsafe { HidD_GetHidGuid(&mut guid) };
    // The list can grow between asking its size and reading it; ask again until it fits.
    for _ in 0..4 {
        let mut length = 0u32;
        if unsafe { CM_Get_Device_Interface_List_SizeW(&mut length, &guid, std::ptr::null(), 0) } != CR_SUCCESS {
            return Vec::new();
        }
        let mut buffer = vec![0u16; length as usize];
        match unsafe { CM_Get_Device_Interface_ListW(&guid, std::ptr::null(), buffer.as_mut_ptr(), length, 0) } {
            CR_SUCCESS => {
                return buffer
                    .split(|&c| c == 0)
                    .filter(|path| !path.is_empty())
                    .map(|path| String::from_utf16_lossy(path).to_lowercase())
                    .filter(|path| is_dualsense_path(path))
                    .collect();
            }
            CR_BUFFER_SMALL => continue,
            _ => return Vec::new(),
        }
    }
    Vec::new()
}

// USB paths name the ids as vid_054c&pid_0ce6; Bluetooth ones as _vid&0002054c_pid&0ce6.
fn is_dualsense_path(path: &str) -> bool {
    path.contains("054c")
        && [dualsense::DUALSENSE, dualsense::DUALSENSE_EDGE]
            .iter()
            .any(|product| path.contains(&format!("pid&{product:04x}")) || path.contains(&format!("pid_{product:04x}")))
}

fn link_of(path: &str) -> Link {
    if path.contains("{00001124-") || path.contains("_vid&0002") { Link::Bluetooth } else { Link::Usb }
}

pub struct Device {
    pub path: String,
    pub product: u16,
    pub link: Link,
    pub output_length: usize,
    feature_length: usize,
    handle: Handle,
    read: Io,
    write: Io,
    write_cancelled: bool,
}

// The handle and buffers belong to the worker thread that opened them.
unsafe impl Send for Device {}

/// Why a device couldn't be opened.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OpenError {
    /// Another program holds it alone.
    Busy,
    Gone,
}

/// The device went away.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Gone;

/// Where the last output report is.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WriteState {
    Idle,
    Sending,
    /// It went (true) or failed (false); said once.
    Done(bool),
    /// Cancelled and still not ended: the pad has stopped answering.
    Stuck,
}

impl Device {
    pub fn open(path: &str) -> Result<Device, OpenError> {
        let wide = win::wide(path);
        let handle = unsafe {
            win::CreateFileW(wide.as_ptr(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ_WRITE, std::ptr::null(),
                OPEN_EXISTING, FILE_FLAG_OVERLAPPED, std::ptr::null_mut())
        };
        if handle == INVALID_HANDLE {
            // ERROR_SHARING_VIOLATION and ERROR_ACCESS_DENIED
            return Err(if matches!(win::last_error(), 32 | 5) { OpenError::Busy } else { OpenError::Gone });
        }
        let mut attributes = Attributes { size: size_of::<Attributes>() as u32, vendor: 0, product: 0, version: 0 };
        let mut caps: Caps = unsafe { std::mem::zeroed() };
        let mut preparsed = 0isize;
        let ok = unsafe {
            HidD_GetAttributes(handle, &mut attributes) != 0
                && HidD_GetPreparsedData(handle, &mut preparsed) != 0
                && {
                    let status = HidP_GetCaps(preparsed, &mut caps);
                    HidD_FreePreparsedData(preparsed);
                    status == HIDP_STATUS_SUCCESS
                }
        };
        match (Io::new(caps.input_length as usize), Io::new((caps.output_length as usize).max(MAX_OUTPUT))) {
            (Some(read), Some(write)) if ok && attributes.vendor == dualsense::VENDOR => Ok(Device {
                path: path.to_owned(),
                product: attributes.product,
                link: link_of(path),
                output_length: caps.output_length as usize,
                feature_length: caps.feature_length as usize,
                handle,
                read,
                write,
                write_cancelled: false,
            }),
            _ => {
                unsafe { win::CloseHandle(handle) };
                Err(OpenError::Gone)
            }
        }
    }

    pub fn read_event(&self) -> Handle {
        self.read.event.handle()
    }

    /// The write's event while one is on its way; it stays set once the write ends, so it's waited on only till then.
    pub fn write_event(&self) -> Option<Handle> {
        self.write.pending.then(|| self.write.event.handle())
    }

    /// A feature report, its first byte the report id. None if the pad doesn't answer in time.
    pub fn feature(&self, id: u8) -> Option<Vec<u8>> {
        // Overlapped, unlike HidD_GetFeature, so a Bluetooth pad dropping out can't hold the worker for seconds.
        let length = self.feature_length.max(64);
        let mut io = Io::new(length)?;
        unsafe { *io.buffer() = id };
        let ok = unsafe {
            win::DeviceIoControl(self.handle, IOCTL_HID_GET_FEATURE, io.buffer(), self.feature_length as u32, io.buffer(),
                self.feature_length as u32, std::ptr::null_mut(), io.overlapped)
        };
        if ok == 0 && win::last_error() != win::ERROR_IO_PENDING {
            return None;
        }
        io.pending = true;
        if !io.wait(FEATURE_TIMEOUT_MS) {
            io.cancel(self.handle);
            return None;
        }
        let mut returned = 0u32;
        let done = unsafe { win::GetOverlappedResult(self.handle, io.overlapped, &mut returned, 0) } != 0;
        done.then(|| io.bytes(length).to_vec())
    }

    /// Starts the next read if none is waiting. False when the device is gone.
    pub fn start_read(&mut self) -> bool {
        if self.read.pending {
            return true;
        }
        let ok = unsafe {
            win::ReadFile(self.handle, self.read.buffer(), self.read.len() as u32, std::ptr::null_mut(), self.read.overlapped)
        };
        // A read that finished at once still signals its event, so both ways end in finish_read.
        self.read.pending = ok != 0 || win::last_error() == win::ERROR_IO_PENDING;
        self.read.pending
    }

    /// The report a finished read brought, or None while it waits.
    pub fn finish_read(&mut self) -> Result<Option<&[u8]>, Gone> {
        if !self.read.pending {
            return Ok(None);
        }
        let mut length = 0u32;
        if unsafe { win::GetOverlappedResult(self.handle, self.read.overlapped, &mut length, 0) } == 0 {
            if win::last_error() == win::ERROR_IO_INCOMPLETE {
                return Ok(None);
            }
            self.read.pending = false;
            return Err(Gone);
        }
        self.read.pending = false;
        Ok(Some(self.read.bytes(length as usize)))
    }

    /// Starts sending one output report. False if one is still on its way or the device refused it.
    pub fn start_write(&mut self, report: &[u8], now: u64) -> bool {
        if self.write.pending || report.len() > self.write.len() {
            return false;
        }
        unsafe {
            std::ptr::copy_nonoverlapping(report.as_ptr(), self.write.buffer(), report.len());
            let ok = win::WriteFile(self.handle, self.write.buffer(), report.len() as u32, std::ptr::null_mut(),
                self.write.overlapped);
            self.write.pending = ok != 0 || win::last_error() == win::ERROR_IO_PENDING;
        }
        (self.write.started, self.write_cancelled) = (now, false);
        self.write.pending
    }

    pub fn poll_write(&mut self, now: u64) -> WriteState {
        if !self.write.pending {
            return WriteState::Idle;
        }
        let mut written = 0u32;
        if unsafe { win::GetOverlappedResult(self.handle, self.write.overlapped, &mut written, 0) } != 0 {
            self.write.pending = false;
            return WriteState::Done(true);
        }
        if win::last_error() != win::ERROR_IO_INCOMPLETE {
            self.write.pending = false;
            return WriteState::Done(false);
        }
        let waited = now.saturating_sub(self.write.started);
        if !self.write_cancelled && waited >= WRITE_TIMEOUT_MS as u64 {
            // A Bluetooth pad going out of range holds writes; the cancel ends this one as failed.
            unsafe { win::CancelIoEx(self.handle, self.write.overlapped) };
            self.write_cancelled = true;
        }
        if self.write_cancelled && waited >= (WRITE_TIMEOUT_MS + CANCEL_WAIT_MS) as u64 { WriteState::Stuck } else { WriteState::Sending }
    }

    /// Sends one report and waits for it, for the last words to a pad. False if it failed or took too long.
    pub fn write(&mut self, report: &[u8]) -> bool {
        if self.write.pending && !self.write.wait(WRITE_TIMEOUT_MS) {
            return false;
        }
        self.poll_write(win::tick());
        self.start_write(report, win::tick())
            && self.write.wait(WRITE_TIMEOUT_MS)
            && self.poll_write(win::tick()) == WriteState::Done(true)
    }
}

impl Drop for Device {
    fn drop(&mut self) {
        // Cancelled requests have a moment to end; any that don't keep their memory (Io leaks it).
        self.read.cancel(self.handle);
        self.write.cancel(self.handle);
        unsafe { win::CloseHandle(self.handle) };
    }
}

// One overlapped request: the OVERLAPPED and its buffer sit on the heap at fixed addresses, held by raw pointer, since
// the kernel writes into both until the request ends. One a driver never ends, even cancelled, is leaked rather than
// freed under it.
struct Io {
    overlapped: *mut Overlapped,
    buffer: *mut [u8],
    event: Event,
    pending: bool,
    started: u64,
}

impl Io {
    fn new(length: usize) -> Option<Io> {
        let event = Event::manual()?;
        Some(Io {
            overlapped: Box::into_raw(Overlapped::new(event.handle())),
            buffer: Box::into_raw(vec![0u8; length.max(1)].into_boxed_slice()),
            event,
            pending: false,
            started: 0,
        })
    }

    fn buffer(&self) -> *mut u8 {
        self.buffer.cast()
    }

    fn len(&self) -> usize {
        self.buffer.len()
    }

    /// The first `length` bytes, once the request has ended.
    fn bytes(&self, length: usize) -> &[u8] {
        unsafe { std::slice::from_raw_parts(self.buffer(), length.min(self.len())) }
    }

    /// Waits up to `ms` for the request to end. The event is manual-reset and only this request's, so set means ended.
    fn wait(&self, ms: u32) -> bool {
        !self.pending || unsafe { win::WaitForSingleObject(self.event.handle(), ms) } == win::WAIT_OBJECT_0
    }

    fn cancel(&mut self, device: Handle) {
        if self.pending {
            unsafe { win::CancelIoEx(device, self.overlapped) };
            self.pending = !self.wait(CANCEL_WAIT_MS);
        }
    }
}

impl Drop for Io {
    fn drop(&mut self) {
        // The event can close either way: the kernel holds its own reference to it while the request is open.
        if !self.pending {
            unsafe {
                drop(Box::from_raw(self.overlapped));
                drop(Box::from_raw(self.buffer));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recognises_dualsense_paths() {
        let usb = r"\\?\hid#vid_054c&pid_0ce6&mi_03#8&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        let bt = r"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0df2#9&2c3d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        let ds4 = r"\\?\hid#vid_054c&pid_09cc&mi_03#8&1a2b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        assert!(is_dualsense_path(usb) && is_dualsense_path(bt) && !is_dualsense_path(ds4));
        assert_eq!((link_of(usb), link_of(bt)), (Link::Usb, Link::Bluetooth));
    }
}
