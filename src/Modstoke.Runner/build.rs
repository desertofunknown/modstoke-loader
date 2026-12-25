fn main() {
    println!("cargo:rerun-if-changed=modstoke.ico");
    let version = env!("CARGO_PKG_VERSION");
    let macros = [
        format!("PACKAGE_VERSION=\"{version}\""),
        format!("PACKAGE_VERSION_NUMBERS={},0", version.replace('.', ",")),
    ];
    embed_resource::compile("modstoke-run.rc", macros).manifest_optional().unwrap();
}
