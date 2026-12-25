//! Startup in Mono games, such as ROUNDS. Their engine runs managed code itself, so there is no .NET runtime to bring:
//! once Unity has made its Mono domain, the target assembly opens in it and Doorstop.Entrypoint.Start() runs there.
use super::*;

type JitInitVersion = unsafe extern "C" fn(domain_name: *const c_char, runtime_version: *const c_char) -> *mut c_void;

static MODULE: AtomicPtr<c_void> = AtomicPtr::new(null_mut());
static ORIGINAL_INIT: AtomicPtr<c_void> = AtomicPtr::new(null_mut());

/// Unity ships the Mono runtime beside the game's exe; IL2CPP games have GameAssembly.dll instead.
pub(crate) fn is_mono_game(game_dir: &Path) -> bool {
    game_dir.join("MonoBleedingEdge").is_dir()
}

/// The target assembly is BepInEx's, so the host keeps its log and state in a Modstoke folder beside it instead.
pub(crate) fn runtime_dir(config_dir: &Path, in_game_folder: bool) -> PathBuf {
    let home = if in_game_folder { config_dir } else { config_dir.parent().unwrap_or(config_dir) };
    let runtime_dir = home.join("Modstoke").join("Runtime");
    let _ = fs::create_dir_all(&runtime_dir);
    runtime_dir
}

pub(crate) fn capture_init(module: Hmodule, original: Farproc) -> Farproc {
    MODULE.store(module, Ordering::SeqCst);
    ORIGINAL_INIT.store(original, Ordering::SeqCst);
    let _ = STATE.captured_function_name.set("mono_jit_init_version".to_string());
    log_line("Captured mono_jit_init_version");
    jit_init_version_detour as Farproc
}

unsafe extern "C" fn jit_init_version_detour(domain_name: *const c_char, runtime_version: *const c_char) -> *mut c_void {
    let original: JitInitVersion = std::mem::transmute(ORIGINAL_INIT.load(Ordering::SeqCst));
    let domain = original(domain_name, runtime_version);
    if !domain.is_null() && !STATE.bootstrap_started.swap(true, Ordering::SeqCst) {
        match start(domain) {
            Ok(()) => write_state("READY", "Modstoke Native Host invoked Doorstop.Entrypoint.Start() in Mono.", None),
            Err(detail) => {
                log_line(&format!("Mono bootstrap failed: {detail}"));
                write_state("FAILED", &detail.to_string(), Some("MonoBootstrapFailure"));
            }
        }
    }
    domain
}

unsafe fn start(domain: *mut c_void) -> Result<(), BootstrapError> {
    let config = STATE
        .config
        .get()
        .ok_or_else(|| BootstrapError::Generic("Native host config was not initialized.".to_string()))?;
    let game_exe = module_path(null_mut())?;
    let module = MODULE.load(Ordering::SeqCst);

    let thread_current: unsafe extern "C" fn() -> *mut c_void = load_symbol(module, b"mono_thread_current\0")?;
    let thread_set_main: unsafe extern "C" fn(*mut c_void) = load_symbol(module, b"mono_thread_set_main\0")?;
    let set_config: unsafe extern "C" fn(*mut c_void, *const c_char, *const c_char) =
        load_symbol(module, b"mono_domain_set_config\0")?;
    let managed_dir: unsafe extern "C" fn() -> *const c_char = load_symbol(module, b"mono_assembly_getrootdir\0")?;
    let open_assembly: unsafe extern "C" fn(*mut c_void, *const c_char) -> *mut c_void =
        load_symbol(module, b"mono_domain_assembly_open\0")?;
    let image_of: unsafe extern "C" fn(*mut c_void) -> *mut c_void = load_symbol(module, b"mono_assembly_get_image\0")?;
    let describe: unsafe extern "C" fn(*const c_char, i32) -> *mut c_void =
        load_symbol(module, b"mono_method_desc_new\0")?;
    let find: unsafe extern "C" fn(*mut c_void, *mut c_void) -> *mut c_void =
        load_symbol(module, b"mono_method_desc_search_in_image\0")?;
    let free_description: unsafe extern "C" fn(*mut c_void) = load_symbol(module, b"mono_method_desc_free\0")?;
    let invoke: unsafe extern "C" fn(*mut c_void, *mut c_void, *mut *mut c_void, *mut *mut c_void) -> *mut c_void =
        load_symbol(module, b"mono_runtime_invoke\0")?;

    // Managed code that asks for the main thread or the app's .config file needs both before anything runs.
    thread_set_main(thread_current());
    let game_dir = game_exe.parent().unwrap_or(Path::new(""));
    set_config(
        domain,
        utf8_path(game_dir)?.as_ptr(),
        utf8_path(&game_exe.with_extension("exe.config"))?.as_ptr(),
    );

    let managed = PathBuf::from(CStr::from_ptr(managed_dir()).to_string_lossy().replace('/', "\\"));
    set_env("DOORSTOP_INITIALIZED", "TRUE");
    set_env_path("DOORSTOP_INVOKE_DLL_PATH", &config.target_assembly);
    set_env_path("DOORSTOP_PROCESS_PATH", &game_exe);
    set_env_path("DOORSTOP_MANAGED_FOLDER_DIR", &managed);
    set_env_path("DOORSTOP_DLL_SEARCH_DIRS", &managed);
    let _ = STATE.managed_folder_directory.set(managed);

    let assembly = open_assembly(domain, utf8_path(&config.target_assembly)?.as_ptr());
    if assembly.is_null() {
        return Err(format!("Mono could not open {}", config.target_assembly.display()).into());
    }
    let description = describe(c"Doorstop.Entrypoint:Start".as_ptr(), TRUE);
    let method = find(description, image_of(assembly));
    free_description(description);
    if method.is_null() {
        return Err(format!("{} has no Doorstop.Entrypoint.Start()", config.target_assembly.display()).into());
    }

    log_line("Invoking Doorstop.Entrypoint.Start() in Mono");
    let mut exception = null_mut();
    invoke(method, null_mut(), null_mut(), &mut exception);
    if exception.is_null() {
        Ok(())
    } else {
        Err(BootstrapError::Generic(format!("Doorstop.Entrypoint.Start() threw {}", describe_object(module, exception)?)))
    }
}

unsafe fn describe_object(module: Hmodule, object: *mut c_void) -> Result<String, BootstrapError> {
    let to_string: unsafe extern "C" fn(*mut c_void, *mut *mut c_void) -> *mut c_void =
        load_symbol(module, b"mono_object_to_string\0")?;
    let to_utf8: unsafe extern "C" fn(*mut c_void) -> *mut c_char = load_symbol(module, b"mono_string_to_utf8\0")?;
    let free: unsafe extern "C" fn(*mut c_void) = load_symbol(module, b"mono_free\0")?;

    let mut nested = null_mut();
    let text = to_string(object, &mut nested);
    if text.is_null() || !nested.is_null() {
        return Ok("an exception that could not be read".to_string());
    }
    let utf8 = to_utf8(text);
    let message = CStr::from_ptr(utf8).to_string_lossy().into_owned();
    free(utf8.cast());
    Ok(message)
}

// Mono takes UTF-8 paths on Windows too.
fn utf8_path(path: &Path) -> Result<CString, BootstrapError> {
    CString::new(path.to_string_lossy().into_owned())
        .map_err(|_| BootstrapError::Generic(format!("{} can't be passed to Mono", path.display())))
}
