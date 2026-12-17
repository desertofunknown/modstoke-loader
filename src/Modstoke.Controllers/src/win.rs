// The few kernel32 calls the service makes, and an event that closes itself.
use std::ffi::c_void;
use std::sync::OnceLock;

pub type Handle = *mut c_void;
/// A COM interface pointer.
pub type Raw = *mut c_void;

pub const WAIT_OBJECT_0: u32 = 0;
pub const WAIT_FAILED: u32 = 0xFFFF_FFFF;
pub const ERROR_IO_INCOMPLETE: u32 = 996;
pub const ERROR_IO_PENDING: u32 = 997;

#[repr(C)]
pub struct Overlapped {
    pub internal: usize,
    pub internal_high: usize,
    pub offset: u32,
    pub offset_high: u32,
    pub event: Handle,
}

impl Overlapped {
    pub fn new(event: Handle) -> Box<Self> {
        Box::new(Overlapped { internal: 0, internal_high: 0, offset: 0, offset_high: 0, event })
    }
}

#[link(name = "kernel32")]
unsafe extern "system" {
    pub fn CreateFileW(name: *const u16, access: u32, share: u32, security: *const c_void, disposition: u32, flags: u32, template: Handle) -> Handle;
    pub fn ReadFile(file: Handle, buffer: *mut u8, length: u32, read: *mut u32, overlapped: *mut Overlapped) -> i32;
    pub fn WriteFile(file: Handle, buffer: *const u8, length: u32, written: *mut u32, overlapped: *mut Overlapped) -> i32;
    pub fn GetOverlappedResult(file: Handle, overlapped: *const Overlapped, transferred: *mut u32, wait: i32) -> i32;
    pub fn DeviceIoControl(device: Handle, code: u32, input: *const u8, input_length: u32, output: *mut u8, output_length: u32,
        returned: *mut u32, overlapped: *mut Overlapped) -> i32;
    pub fn CancelIoEx(file: Handle, overlapped: *const Overlapped) -> i32;
    pub fn CloseHandle(handle: Handle) -> i32;
    pub fn GetLastError() -> u32;
    fn QueryPerformanceCounter(count: *mut i64) -> i32;
    fn QueryPerformanceFrequency(frequency: *mut i64) -> i32;
    fn CreateEventW(security: *const c_void, manual_reset: i32, initial: i32, name: *const u16) -> Handle;
    fn CreateWaitableTimerExW(security: *const c_void, name: *const u16, flags: u32, access: u32) -> Handle;
    fn SetWaitableTimer(timer: Handle, due: *const i64, period: i32, routine: *const c_void, argument: *const c_void, resume: i32) -> i32;
    fn SetEvent(event: Handle) -> i32;
    pub fn WaitForSingleObject(handle: Handle, milliseconds: u32) -> u32;
    pub fn WaitForMultipleObjects(count: u32, handles: *const Handle, wait_all: i32, milliseconds: u32) -> u32;
}

/// Milliseconds on the performance counter: the tick count moves in 15.6 ms steps, too coarse for a few ms between reports.
pub fn tick() -> u64 {
    static FREQUENCY: OnceLock<u128> = OnceLock::new();
    let frequency = *FREQUENCY.get_or_init(|| {
        let mut frequency = 0i64;
        unsafe { QueryPerformanceFrequency(&mut frequency) };
        frequency.max(1) as u128
    });
    let mut count = 0i64;
    unsafe { QueryPerformanceCounter(&mut count) };
    (count.max(0) as u128 * 1000 / frequency) as u64
}

pub fn last_error() -> u32 {
    unsafe { GetLastError() }
}

pub struct Event(Handle);

// The handle is the kernel's, waited on and set from any thread.
unsafe impl Send for Event {}
unsafe impl Sync for Event {}

impl Event {
    /// A manual-reset event, as overlapped I/O wants: each read or write clears it as it starts.
    pub fn manual() -> Option<Event> {
        let handle = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        (!handle.is_null()).then_some(Event(handle))
    }

    /// An auto-reset event: one wait takes the signal.
    pub fn auto() -> Option<Event> {
        let handle = unsafe { CreateEventW(std::ptr::null(), 0, 0, std::ptr::null()) };
        (!handle.is_null()).then_some(Event(handle))
    }

    pub fn handle(&self) -> Handle {
        self.0
    }

    pub fn set(&self) {
        unsafe { SetEvent(self.0) };
    }
}

impl Drop for Event {
    fn drop(&mut self) {
        unsafe { CloseHandle(self.0) };
    }
}

/// A timer waited on beside the I/O events, high resolution where Windows has one: a wait's own timeout can wake up to
/// 15.6 ms late.
pub struct Timer(Handle);

unsafe impl Send for Timer {}

impl Timer {
    pub fn new() -> Option<Timer> {
        // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, else a plain one; TIMER_ALL_ACCESS.
        let create = |flags| unsafe { CreateWaitableTimerExW(std::ptr::null(), std::ptr::null(), flags, 0x1F_0003) };
        let handle = Some(create(0x2)).filter(|handle| !handle.is_null()).unwrap_or_else(|| create(0));
        (!handle.is_null()).then_some(Timer(handle))
    }

    pub fn handle(&self) -> Handle {
        self.0
    }

    /// Sets it to fire once, `wait` from now.
    pub fn arm(&self, wait: std::time::Duration) -> bool {
        let due = -((wait.as_nanos() / 100).max(1) as i64);
        unsafe { SetWaitableTimer(self.0, &due, 0, std::ptr::null(), std::ptr::null(), 0) != 0 }
    }
}

impl Drop for Timer {
    fn drop(&mut self) {
        unsafe { CloseHandle(self.0) };
    }
}

/// Slot n of a COM interface's vtable.
///
/// # Safety
/// `this` is a live interface pointer whose vtable has at least n + 1 slots.
pub unsafe fn slot(this: Raw, n: usize) -> *const c_void {
    unsafe { *(*(this as *const *const *const c_void)).add(n) }
}

/// # Safety
/// `this` is a live interface pointer the caller holds a reference on.
pub unsafe fn release(this: Raw) {
    let call: unsafe extern "system" fn(Raw) -> u32 = unsafe { std::mem::transmute(slot(this, 2)) };
    unsafe { call(this) };
}

pub fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}
