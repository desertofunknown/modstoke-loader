// Builds libopus from Xiph's release in vendor/opus, for the speaker's sound over Bluetooth. The file lists are the
// release's own; only the float codec goes in, without its neural network parts or hand-written SIMD.
use std::path::Path;

const LISTS: [(&str, &str); 5] = [
    ("celt_sources.mk", "CELT_SOURCES"),
    ("silk_sources.mk", "SILK_SOURCES"),
    ("silk_sources.mk", "SILK_SOURCES_FLOAT"),
    ("opus_sources.mk", "OPUS_SOURCES"),
    ("opus_sources.mk", "OPUS_SOURCES_FLOAT"),
];

fn main() {
    let root = Path::new("vendor/opus");
    let mut build = cc::Build::new();
    for (file, name) in LISTS {
        let text = std::fs::read_to_string(root.join(file)).unwrap_or_else(|error| panic!("{file}: {error}"));
        let sources = list(&text, name);
        assert!(!sources.is_empty(), "{name} isn't in {file}");
        for source in sources {
            build.file(root.join(source));
        }
    }
    for dir in ["include", "celt", "silk", "silk/float"] {
        build.include(root.join(dir));
    }
    // As the release's CMake build sets them for MSVC; the warnings are upstream's to fix.
    for define in ["OPUS_BUILD", "USE_ALLOCA", "HAVE_LRINT", "HAVE_LRINTF", "ENABLE_HARDENING"] {
        build.define(define, None);
    }
    build.warnings(false).cargo_warnings(false).compile("opus");
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=vendor/opus");
}

// The paths in one variable of an automake list: `NAME = \`, then a path a line, each line but the last ending in `\`.
fn list<'a>(text: &'a str, name: &str) -> Vec<&'a str> {
    let mut lines = text.lines().skip_while(|line| line.split_once('=').is_none_or(|(left, _)| left.trim() != name));
    let Some(first) = lines.next() else { return Vec::new() };
    let mut sources = Vec::new();
    let mut line = first.split_once('=').map_or("", |(_, right)| right);
    loop {
        let more = line.trim_end().ends_with('\\');
        let path = line.trim().trim_end_matches('\\').trim();
        if !path.is_empty() {
            sources.push(path);
        }
        match lines.next() {
            Some(next) if more => line = next,
            _ => return sources,
        }
    }
}
