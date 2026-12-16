//! KKSR texture cache (2026-11-17, the standalone renderer's asset cache, first block; docs/standalone/进度.md).
//!
//! What the game decodes from an image file (a card's skin overlay, a Sideloader PNG ...) is stored once under the content hash
//! of that file - the very bytes Unity's decoder made (format, size, mip chain as Unity holds them) - and read back by
//! memory-mapping on the next load: no decoding. The key is the content, so a changed card or a patched mod file is a new
//! key by itself; what Unity makes from the same bytes also depends on the texture it decodes into (its format and whether it
//! has mips): that is part of the key too (the caller builds the file name).
//!
//! Only the standard library (no third-party crates): xxHash64 for the key, Win32 file mapping for the read, one writer
//! thread so a store never waits for the disk. C ABI for the host plugin (KKSR.Host, TexCache.cs).
//!
//! File: 32-byte header (magic "KKTC0001", width u32, height u32, format i32, mips i32, data length u64), then the data.

use std::ffi::c_void;
use std::fs;
use std::io::Write;
use std::os::windows::ffi::OsStringExt;
use std::path::PathBuf;
use std::sync::mpsc::{channel, Sender};
use std::sync::{Mutex, OnceLock};
use std::thread;

const MAGIC: &[u8; 8] = b"KKTC0001";
const HEADER: usize = 32;

// ---- xxHash64 (Yann Collet's algorithm, the published constants)

const P1: u64 = 0x9E37_79B1_85EB_CA87;
const P2: u64 = 0xC2B2_AE3D_27D4_EB4F;
const P3: u64 = 0x1656_67B1_9E37_79F9;
const P4: u64 = 0x85EB_CA77_C2B2_AE63;
const P5: u64 = 0x27D4_EB2F_1656_67C5;

#[inline(always)]
fn rd64(b: &[u8], i: usize) -> u64 {
    u64::from_le_bytes(b[i..i + 8].try_into().unwrap())
}

#[inline(always)]
fn rd32(b: &[u8], i: usize) -> u64 {
    u32::from_le_bytes(b[i..i + 4].try_into().unwrap()) as u64
}

#[inline(always)]
fn round(acc: u64, input: u64) -> u64 {
    acc.wrapping_add(input.wrapping_mul(P2)).rotate_left(31).wrapping_mul(P1)
}

#[inline(always)]
fn merge(acc: u64, v: u64) -> u64 {
    (acc ^ round(0, v)).wrapping_mul(P1).wrapping_add(P4)
}

pub fn xxh64(b: &[u8], seed: u64) -> u64 {
    let n = b.len();
    let mut i = 0;
    let mut h = if n >= 32 {
        let (mut v1, mut v2, mut v3, mut v4) = (seed.wrapping_add(P1).wrapping_add(P2), seed.wrapping_add(P2), seed, seed.wrapping_sub(P1));
        while i + 32 <= n {
            v1 = round(v1, rd64(b, i));
            v2 = round(v2, rd64(b, i + 8));
            v3 = round(v3, rd64(b, i + 16));
            v4 = round(v4, rd64(b, i + 24));
            i += 32;
        }
        let mut h = v1.rotate_left(1).wrapping_add(v2.rotate_left(7)).wrapping_add(v3.rotate_left(12)).wrapping_add(v4.rotate_left(18));
        h = merge(h, v1);
        h = merge(h, v2);
        h = merge(h, v3);
        merge(h, v4)
    } else {
        seed.wrapping_add(P5)
    };
    h = h.wrapping_add(n as u64);
    while i + 8 <= n {
        h ^= round(0, rd64(b, i));
        h = h.rotate_left(27).wrapping_mul(P1).wrapping_add(P4);
        i += 8;
    }
    if i + 4 <= n {
        h ^= rd32(b, i).wrapping_mul(P1);
        h = h.rotate_left(23).wrapping_mul(P2).wrapping_add(P3);
        i += 4;
    }
    while i < n {
        h ^= (b[i] as u64).wrapping_mul(P5);
        h = h.rotate_left(11).wrapping_mul(P1);
        i += 1;
    }
    h ^= h >> 33;
    h = h.wrapping_mul(P2);
    h ^= h >> 29;
    h = h.wrapping_mul(P3);
    h ^ (h >> 32)
}

/// The content hash of n bytes at p (xxHash64, seed 0).
#[no_mangle]
pub extern "C" fn tc_hash(p: *const u8, n: usize) -> u64 {
    if p.is_null() || n == 0 {
        return 0;
    }
    xxh64(unsafe { std::slice::from_raw_parts(p, n) }, 0)
}

/// A 128-bit content hash of n bytes at p (the cache key; 2026-11-17: at least 128 bits): xxHash64 with seed 0
/// in out[0], with seed 0x9E3779B97F4A7C15 in out[1].
#[no_mangle]
pub extern "C" fn tc_hash128(p: *const u8, n: usize, out: *mut u64) {
    if out.is_null() {
        return;
    }
    let b: &[u8] = if p.is_null() || n == 0 { &[] } else { unsafe { std::slice::from_raw_parts(p, n) } };
    unsafe {
        *out = xxh64(b, 0);
        *out.add(1) = xxh64(b, 0x9E37_79B9_7F4A_7C15);
    }
}

/// 1 when the n bytes at a and b are the same (the verify mode's comparison of a cached texture with a fresh decode).
#[no_mangle]
pub extern "C" fn tc_equal(a: *const u8, b: *const u8, n: usize) -> i32 {
    if a.is_null() || b.is_null() {
        return 0;
    }
    unsafe { (std::slice::from_raw_parts(a, n) == std::slice::from_raw_parts(b, n)) as i32 }
}

// ---- reading: the file mapped, its data handed out until tc_close

type Handle = *mut c_void;

#[link(name = "kernel32")]
extern "system" {
    fn CreateFileW(name: *const u16, access: u32, share: u32, sec: *mut c_void, disp: u32, flags: u32, template: Handle) -> Handle;
    fn GetFileSizeEx(file: Handle, size: *mut i64) -> i32;
    fn CreateFileMappingW(file: Handle, sec: *mut c_void, protect: u32, hi: u32, lo: u32, name: *const u16) -> Handle;
    fn MapViewOfFile(map: Handle, access: u32, hi: u32, lo: u32, bytes: usize) -> *mut c_void;
    fn UnmapViewOfFile(base: *const c_void) -> i32;
    fn CloseHandle(h: Handle) -> i32;
}

const GENERIC_READ: u32 = 0x8000_0000;
const FILE_SHARE_READ: u32 = 1;
const FILE_SHARE_DELETE: u32 = 4;
const OPEN_EXISTING: u32 = 3;
const FILE_FLAG_SEQUENTIAL_SCAN: u32 = 0x0800_0000;
const PAGE_READONLY: u32 = 2;
const FILE_MAP_READ: u32 = 4;
const INVALID: Handle = -1isize as Handle;

#[repr(C)]
pub struct Entry {
    pub data: *const u8,
    pub length: u64,
    pub width: u32,
    pub height: u32,
    pub format: i32,
    pub mips: i32,
    view: *const c_void,
}

/// Maps the cache file at path (UTF-16, zero-ended). 1 and *out filled (its data valid until tc_close), 0 when there is
/// none or it is not a whole entry.
#[no_mangle]
pub extern "C" fn tc_open(path: *const u16, out: *mut Entry) -> i32 {
    if path.is_null() || out.is_null() {
        return 0;
    }
    unsafe {
        let f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, std::ptr::null_mut(), OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, std::ptr::null_mut());
        if f == INVALID || f.is_null() {
            return 0;
        }
        let mut size = 0i64;
        if GetFileSizeEx(f, &mut size) == 0 || (size as usize) < HEADER {
            CloseHandle(f);
            return 0;
        }
        let m = CreateFileMappingW(f, std::ptr::null_mut(), PAGE_READONLY, 0, 0, std::ptr::null());
        CloseHandle(f);
        if m.is_null() {
            return 0;
        }
        let view = MapViewOfFile(m, FILE_MAP_READ, 0, 0, 0) as *const u8;
        CloseHandle(m); // the view keeps the mapping
        if view.is_null() {
            return 0;
        }
        let h = std::slice::from_raw_parts(view, HEADER);
        let length = u64::from_le_bytes(h[24..32].try_into().unwrap());
        if &h[0..8] != MAGIC || HEADER as u64 + length != size as u64 {
            UnmapViewOfFile(view as *const c_void);
            return 0;
        }
        *out = Entry {
            data: view.add(HEADER),
            length,
            width: u32::from_le_bytes(h[8..12].try_into().unwrap()),
            height: u32::from_le_bytes(h[12..16].try_into().unwrap()),
            format: i32::from_le_bytes(h[16..20].try_into().unwrap()),
            mips: i32::from_le_bytes(h[20..24].try_into().unwrap()),
            view: view as *const c_void,
        };
        1
    }
}

/// Lets go of an entry tc_open filled.
#[no_mangle]
pub extern "C" fn tc_close(entry: *mut Entry) {
    if entry.is_null() {
        return;
    }
    unsafe {
        if !(*entry).view.is_null() {
            UnmapViewOfFile((*entry).view);
            (*entry).view = std::ptr::null();
            (*entry).data = std::ptr::null();
        }
    }
}

// ---- writing: copied at once, written by one thread (temp file, then renamed: a reader never sees half an entry)

struct Job {
    path: PathBuf,
    bytes: Vec<u8>,
}

fn writer() -> &'static Mutex<Sender<Job>> {
    static W: OnceLock<Mutex<Sender<Job>>> = OnceLock::new();
    W.get_or_init(|| {
        let (tx, rx) = channel::<Job>();
        thread::Builder::new()
            .name("kksr-texcache-writer".into())
            .spawn(move || {
                for job in rx {
                    let tmp = job.path.with_extension("tmp");
                    let ok = fs::File::create(&tmp).and_then(|mut f| f.write_all(&job.bytes)).is_ok();
                    if ok {
                        let _ = fs::rename(&tmp, &job.path);
                    } else {
                        let _ = fs::remove_file(&tmp);
                    }
                    PENDING.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
                }
            })
            .expect("texcache writer");
        Mutex::new(tx)
    })
}

static PENDING: std::sync::atomic::AtomicI64 = std::sync::atomic::AtomicI64::new(0);

fn wide_path(p: *const u16) -> Option<PathBuf> {
    if p.is_null() {
        return None;
    }
    unsafe {
        let mut n = 0;
        while *p.add(n) != 0 {
            n += 1;
        }
        Some(PathBuf::from(std::ffi::OsString::from_wide(std::slice::from_raw_parts(p, n))))
    }
}

/// Stores length bytes at data as the entry at path (UTF-16, zero-ended); the bytes are copied before it returns, the file
/// written in the background. 1 when queued.
#[no_mangle]
pub extern "C" fn tc_store(path: *const u16, width: u32, height: u32, format: i32, mips: i32, data: *const u8, length: u64) -> i32 {
    let Some(path) = wide_path(path) else { return 0 };
    if data.is_null() || length == 0 {
        return 0;
    }
    let mut bytes = Vec::with_capacity(HEADER + length as usize);
    bytes.extend_from_slice(MAGIC);
    bytes.extend_from_slice(&width.to_le_bytes());
    bytes.extend_from_slice(&height.to_le_bytes());
    bytes.extend_from_slice(&format.to_le_bytes());
    bytes.extend_from_slice(&mips.to_le_bytes());
    bytes.extend_from_slice(&length.to_le_bytes());
    bytes.extend_from_slice(unsafe { std::slice::from_raw_parts(data, length as usize) });
    if let Some(dir) = path.parent() {
        let _ = fs::create_dir_all(dir);
    }
    PENDING.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let sent = writer().lock().map(|tx| tx.send(Job { path, bytes }).is_ok()).unwrap_or(false);
    if !sent {
        PENDING.fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
    }
    sent as i32
}

/// Entries queued and not yet on disk.
#[no_mangle]
pub extern "C" fn tc_pending() -> i64 {
    PENDING.load(std::sync::atomic::Ordering::SeqCst)
}

#[cfg(test)]
mod tests {
    use super::xxh64;
    #[test]
    fn known_values() {
        // the reference implementation's values
        assert_eq!(xxh64(b"", 0), 0xEF46_DB37_51D8_E999);
        assert_eq!(xxh64(b"a", 0), 0xD24E_C4F1_A98C_6E5B);
        assert_eq!(xxh64(b"abc", 0), 0x44BC_2CF5_AD77_0999);
    }
}
