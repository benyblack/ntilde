use libc::{c_char, c_int};
use portable_pty::{CommandBuilder, NativePtySystem, PtySize, PtySystem};

/// Serializes every test in this crate that creates or destroys OS handles.
///
/// Crate-level rather than per-module, and that scope is the whole point. Cargo runs tests as parallel
/// threads inside **one process**, and these tests assert on process-wide state:
///
/// - Windows reuses handle values eagerly, so after a `CloseHandle` the same numeric value can be
///   handed back to a `CreatePipe` on another thread. `is_open(closed_value)` then reports someone
///   else's live handle as ours.
/// - `GetProcessHandleCount` is perturbed by any concurrent handle activity.
///
/// A module-local lock was not enough: the spawn tests in `last_error_tests`, `close_kills_child_tests`
/// and `cancel_read_tests` all create PTYs — and therefore handles — from outside
/// `handle_ownership_tests`, so they could still reuse a value or inflate a count. Review on #238
/// caught that; the first version of this fix reduced the race instead of removing it.
///
/// Poisoning is ignored so one panicking test cannot cascade into spurious failures across the rest.
#[cfg(test)]
pub(crate) fn handle_test_lock() -> std::sync::MutexGuard<'static, ()> {
    static LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
    LOCK.lock().unwrap_or_else(|e| e.into_inner())
}
use std::ffi::CStr;
use std::io::{Read, Write};
use std::panic::{catch_unwind, AssertUnwindSafe};
#[cfg(windows)]
use std::sync::atomic::{AtomicU32, Ordering};

#[cfg(windows)]
mod win32 {
    use super::*;
    use std::os::windows::io::FromRawHandle;
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Console::{
        ClosePseudoConsole, CreatePseudoConsole, GetConsoleWindow, COORD, HPCON,
    };
    use windows_sys::Win32::System::Pipes::CreatePipe;
    use windows_sys::Win32::System::Threading::{
        CreateProcessW, DeleteProcThreadAttributeList, InitializeProcThreadAttributeList,
        UpdateProcThreadAttribute, EXTENDED_STARTUPINFO_PRESENT, LPPROC_THREAD_ATTRIBUTE_LIST,
        PROCESS_INFORMATION, STARTUPINFOEXW,
    };

    pub const PSEUDOCONSOLE_PASSTHROUGH: u32 = 0x8;
    pub const PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE: usize = 0x00020016;

    /// True when this process is attached to a real console window. A GUI (WinExe)
    /// app returns false even when launched from a terminal, since it never allocates
    /// a console. Used to avoid the PSEUDOCONSOLE_PASSTHROUGH path, which drops child
    /// stdout when no real console is present.
    pub fn host_has_real_console() -> bool {
        (unsafe { GetConsoleWindow() }) != 0
    }

    /// Owns a Win32 handle and closes it on drop.
    ///
    /// `spawn_with_passthrough` has five failure exits between creating its first pipe and
    /// handing the surviving handles to the caller. Each one used to `return Err(..)` without
    /// closing whatever it had already created, so a shell that failed to launch leaked two to
    /// four kernel handles per attempt (#120 item 4). Making ownership explicit removes the whole
    /// class of mistake instead of patching the exits one at a time — the compiler now enforces
    /// that a handle is either dropped or deliberately released.
    struct OwnedHandle(HANDLE);

    impl OwnedHandle {
        fn get(&self) -> HANDLE {
            self.0
        }

        /// Gives up ownership. The returned handle is the caller's to close.
        fn release(mut self) -> HANDLE {
            let handle = self.0;
            self.0 = INVALID_HANDLE_VALUE;
            handle
        }
    }

    impl Drop for OwnedHandle {
        fn drop(&mut self) {
            // 0 as well as INVALID_HANDLE_VALUE: windows-sys models HANDLE as an integer, and a
            // zeroed struct field is a plausible source of 0 here.
            if self.0 != INVALID_HANDLE_VALUE && self.0 != 0 {
                unsafe { CloseHandle(self.0) };
            }
        }
    }

    /// Owns an HPCON and closes it on drop. Same reasoning as [`OwnedHandle`]: on the
    /// `CreateProcessW` failure path this was closed by hand, and on the two exits before it the
    /// pseudoconsole did not exist yet — but relying on that reading each time an exit is added is
    /// how the leaks appeared in the first place.
    struct OwnedPseudoConsole(HPCON);

    impl OwnedPseudoConsole {
        fn get(&self) -> HPCON {
            self.0
        }

        fn release(mut self) -> HPCON {
            let handle = self.0;
            self.0 = 0;
            handle
        }
    }

    impl Drop for OwnedPseudoConsole {
        fn drop(&mut self) {
            if self.0 != 0 {
                unsafe { ClosePseudoConsole(self.0) };
            }
        }
    }

    /// An initialized PROC_THREAD_ATTRIBUTE_LIST plus its backing buffer.
    ///
    /// `DeleteProcThreadAttributeList` releases allocations the list makes internally; freeing the
    /// buffer alone is not enough. It was called only on the `CreateProcessW` failure path, so
    /// every *successful* spawn leaked those internals — the opposite of the usual pattern, and
    /// easy to miss because the buffer itself is a `Vec` that does get dropped.
    struct OwnedAttributeList {
        buffer: Vec<u8>,
    }

    impl OwnedAttributeList {
        /// Sizes, allocates and initializes a list with room for `count` attributes.
        fn with_capacity(count: u32) -> Result<Self, anyhow::Error> {
            unsafe {
                let mut size: usize = 0;
                // The sizing call is *expected* to fail with ERROR_INSUFFICIENT_BUFFER; only the
                // size it writes back is meaningful, so check that rather than the return value.
                InitializeProcThreadAttributeList(null_mut(), count, 0, &mut size);
                if size == 0 {
                    return Err(anyhow::anyhow!(
                        "InitializeProcThreadAttributeList returned a zero size: {}",
                        std::io::Error::last_os_error()
                    ));
                }

                let mut buffer = vec![0u8; size];
                if InitializeProcThreadAttributeList(
                    buffer.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST,
                    count,
                    0,
                    &mut size,
                ) == 0
                {
                    return Err(anyhow::anyhow!(
                        "InitializeProcThreadAttributeList failed: {}",
                        std::io::Error::last_os_error()
                    ));
                }

                Ok(Self { buffer })
            }
        }

        fn as_ptr(&mut self) -> LPPROC_THREAD_ATTRIBUTE_LIST {
            self.buffer.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST
        }
    }

    impl Drop for OwnedAttributeList {
        fn drop(&mut self) {
            unsafe {
                DeleteProcThreadAttributeList(
                    self.buffer.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST
                )
            };
        }
    }

    pub fn spawn_with_passthrough(
        cmd: &str,
        args: Option<&str>,
        cwd: Option<&str>,
        cols: u16,
        rows: u16,
        extra_envs: &[(String, String)],
    ) -> Result<(Box<dyn Read + Send>, Box<dyn Write + Send>, HPCON, HANDLE), anyhow::Error> {
        unsafe {
            let mut h_in_read: HANDLE = INVALID_HANDLE_VALUE;
            let mut h_in_write: HANDLE = INVALID_HANDLE_VALUE;
            let mut h_out_read: HANDLE = INVALID_HANDLE_VALUE;
            let mut h_out_write: HANDLE = INVALID_HANDLE_VALUE;

            if CreatePipe(&mut h_in_read, &mut h_in_write, null_mut(), 0) == 0 {
                return Err(anyhow::anyhow!(
                    "Failed to create input pipe: {}",
                    std::io::Error::last_os_error()
                ));
            }
            // Take ownership immediately, before the next call that can fail. Everything from here
            // to the final `release()` calls is leak-free on any early return (#120 item 4).
            let in_read = OwnedHandle(h_in_read);
            let in_write = OwnedHandle(h_in_write);

            if CreatePipe(&mut h_out_read, &mut h_out_write, null_mut(), 0) == 0 {
                return Err(anyhow::anyhow!(
                    "Failed to create output pipe: {}",
                    std::io::Error::last_os_error()
                ));
            }
            let out_read = OwnedHandle(h_out_read);
            let out_write = OwnedHandle(h_out_write);

            let size = COORD {
                X: cols as i16,
                Y: rows as i16,
            };
            let mut h_pc: HPCON = 0;
            let res = CreatePseudoConsole(
                size,
                in_read.get(),
                out_write.get(),
                PSEUDOCONSOLE_PASSTHROUGH,
                &mut h_pc,
            );
            if res != 0 {
                return Err(anyhow::anyhow!("CreatePseudoConsole failed: {:x}", res));
            }
            let pseudo_console = OwnedPseudoConsole(h_pc);

            // The pseudoconsole duplicated what it needs; our ends of those two pipes are done.
            // Dropping the guards closes them, which is what the explicit CloseHandle calls here
            // used to do.
            drop(in_read);
            drop(out_write);

            let mut si_ex: STARTUPINFOEXW = std::mem::zeroed();
            si_ex.StartupInfo.cb = std::mem::size_of::<STARTUPINFOEXW>() as u32;

            let mut attr_list = OwnedAttributeList::with_capacity(1)?;
            let lp_attr_list = attr_list.as_ptr();

            // A failure here means the child would launch with no pseudoconsole attached: it would
            // inherit this process's console (or none at all), so its output would never reach our
            // pipes. Previously unchecked, which turned that into a silently blank tab.
            if UpdateProcThreadAttribute(
                lp_attr_list,
                0,
                PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                pseudo_console.get() as *const _,
                std::mem::size_of::<HPCON>(),
                null_mut(),
                null_mut(),
            ) == 0
            {
                return Err(anyhow::anyhow!(
                    "UpdateProcThreadAttribute(PSEUDOCONSOLE) failed: {}",
                    std::io::Error::last_os_error()
                ));
            }
            si_ex.lpAttributeList = lp_attr_list;

            let mut pi: PROCESS_INFORMATION = std::mem::zeroed();
            // Quote the executable when its path contains whitespace and
            // isn't already quoted. CreateProcessW with lpApplicationName
            // NULL uses heuristics to find the exe boundary in lpCommandLine
            // -- for `C:\Program Files\PowerShell\7\pwsh.exe -NoLogo ...`
            // it first tries `C:\Program.exe` and only falls back to the
            // longer prefix if that fails, which breaks for many users.
            // Wrapping the exe in quotes removes the ambiguity.
            let needs_quoting = cmd.contains(char::is_whitespace) && !cmd.starts_with('"');
            let mut full_cmd = if needs_quoting {
                format!("\"{}\"", cmd)
            } else {
                cmd.to_string()
            };
            if let Some(a) = args {
                full_cmd.push(' ');
                full_cmd.push_str(a);
            }
            let mut cmd_utf16: Vec<u16> = full_cmd.encode_utf16().chain(Some(0)).collect();
            let cwd_utf16: Option<Vec<u16>> =
                cwd.map(|s| s.encode_utf16().chain(Some(0)).collect());

            // Prepare environment block.
            // TERM keeps xterm compatibility while COLORTERM=truecolor allows apps
            // (e.g. chafa/superfile) to select full RGB output instead of dithered
            // 16/256-color fallback blocks.
            let mut env_map: std::collections::HashMap<String, String> = std::env::vars().collect();
            env_map.insert("TERM".to_string(), "xterm-256color".to_string());
            env_map.insert("COLORTERM".to_string(), "truecolor".to_string());
            env_map.insert("TERM_PROGRAM".to_string(), "Ntilde".to_string());
            // Caller-supplied overrides take precedence so shell-integration
            // providers (e.g. zsh's ZDOTDIR) can steer shell startup.
            for (k, v) in extra_envs {
                env_map.insert(k.clone(), v.clone());
            }

            let mut env_block: Vec<u16> = Vec::new();
            for (key, value) in env_map {
                let entry = format!("{}={}\0", key, value);
                env_block.extend(entry.encode_utf16());
            }
            env_block.push(0); // Final double null terminator

            let created = CreateProcessW(
                null(),
                cmd_utf16.as_mut_ptr(),
                null_mut(),
                null_mut(),
                0,
                EXTENDED_STARTUPINFO_PRESENT
                    | windows_sys::Win32::System::Threading::CREATE_UNICODE_ENVIRONMENT,
                env_block.as_mut_ptr() as *mut _,
                cwd_utf16.as_ref().map_or(null(), |v| v.as_ptr()),
                &si_ex.StartupInfo,
                &mut pi,
            );

            if created == 0 {
                // No manual cleanup: pseudo_console, attr_list, out_read and in_write all drop on
                // the way out. The two pipe handles were leaking here before.
                return Err(anyhow::anyhow!(
                    "CreateProcessW failed: {}",
                    std::io::Error::last_os_error()
                ));
            }

            CloseHandle(pi.hThread);

            // The attribute list has done its job; dropping it calls DeleteProcThreadAttributeList,
            // which the success path never did.
            drop(attr_list);

            // Ownership of these three moves to the caller (File takes the raw handles, and
            // PtyState closes the HPCON), so release them from the guards rather than dropping.
            let reader = std::fs::File::from_raw_handle(out_read.release() as _);
            let writer = std::fs::File::from_raw_handle(in_write.release() as _);

            Ok((
                Box::new(reader) as Box<dyn Read + Send>,
                Box::new(writer) as Box<dyn Write + Send>,
                pseudo_console.release(),
                pi.hProcess,
            ))
        }
    }

    #[cfg(test)]
    mod handle_ownership_tests {
        use super::*;
        use windows_sys::Win32::Foundation::GetHandleInformation;
        use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessHandleCount};

        /// Non-zero while `handle` is still an open handle in this process.
        ///
        /// Only meaningful while [`crate::handle_test_lock`] is held — see the note there about value reuse.
        fn is_open(handle: HANDLE) -> bool {
            let mut flags: u32 = 0;
            (unsafe { GetHandleInformation(handle, &mut flags) }) != 0
        }

        fn handle_count() -> u32 {
            let mut count: u32 = 0;
            assert_ne!(
                unsafe { GetProcessHandleCount(GetCurrentProcess(), &mut count) },
                0,
                "GetProcessHandleCount failed"
            );
            count
        }

        fn new_pipe() -> (HANDLE, HANDLE) {
            let mut read: HANDLE = INVALID_HANDLE_VALUE;
            let mut write: HANDLE = INVALID_HANDLE_VALUE;
            assert_ne!(
                unsafe { CreatePipe(&mut read, &mut write, null_mut(), 0) },
                0,
                "CreatePipe failed"
            );
            (read, write)
        }

        #[test]
        fn owned_handle_closes_on_drop() {
            let _guard = crate::handle_test_lock();
            let (read, write) = new_pipe();
            assert!(is_open(read));

            drop(OwnedHandle(read));

            assert!(!is_open(read), "drop should have closed the handle");
            unsafe { CloseHandle(write) };
        }

        #[test]
        fn owned_handle_release_keeps_the_handle_open() {
            let _guard = crate::handle_test_lock();
            // The success path hands these to std::fs::File, so release must *not* close.
            let (read, write) = new_pipe();

            let released = OwnedHandle(read).release();

            assert_eq!(released, read);
            assert!(is_open(read), "release must leave the handle open");
            unsafe { CloseHandle(read) };
            unsafe { CloseHandle(write) };
        }

        #[test]
        fn owned_handle_tolerates_sentinel_values() {
            // Guards are constructed from out-params that stay at their sentinel when a call
            // fails, so dropping one of those must not call CloseHandle on garbage.
            drop(OwnedHandle(INVALID_HANDLE_VALUE));
            drop(OwnedHandle(0));
        }

        #[test]
        fn attribute_list_initializes_and_deletes() {
            // Also exercises the Drop path: DeleteProcThreadAttributeList on a list that was
            // successfully initialized. The success path never called this before.
            let mut list = OwnedAttributeList::with_capacity(1).expect("attribute list");
            assert!(!list.as_ptr().is_null());
        }

        // The regression test for #120 item 4. A command that cannot be launched drives
        // spawn_with_passthrough to its CreateProcessW failure exit, which used to return without
        // closing the two pipe handles it still owned - two kernel handles per attempt, forever.
        //
        // Asserted on this process's handle count rather than on internals: that is the property
        // that actually matters, and it fails loudly against the old code (~2 handles x 200
        // attempts) while being insensitive to how the fix is written.
        #[test]
        fn failed_spawn_does_not_leak_handles() {
            let _guard = crate::handle_test_lock();
            let bogus = "ntilde-no-such-executable-4f2c9a.exe";

            // Warm up: the first few attempts touch lazily-initialized OS and CRT state, which
            // moves the handle count for reasons unrelated to the leak.
            for _ in 0..5 {
                let _ = spawn_with_passthrough(bogus, None, None, 80, 24, &[]);
            }

            let before = handle_count();
            const ATTEMPTS: u32 = 200;
            for _ in 0..ATTEMPTS {
                let result = spawn_with_passthrough(bogus, None, None, 80, 24, &[]);
                assert!(result.is_err(), "spawning {bogus} should fail");
            }
            let after = handle_count();

            // Generous ceiling: unrelated machinery may hold a few handles. The pre-fix leak is
            // 2 x ATTEMPTS = 400, so this is unambiguous either way.
            let growth = after.saturating_sub(before);
            assert!(
                growth < 20,
                "handle count grew by {growth} over {ATTEMPTS} failed spawns \
                 (before={before}, after={after}) - handles are leaking"
            );
        }
    }
}

use std::sync::{Arc, Mutex};

// Last-failure channel (#120 item 3).
//
// Every failure exit in pty_spawn_impl returned a bare null pointer, so the managed side could
// only ever say "Failed to create Rust PTY session." — "shell binary not found", "cwd does not
// exist" and "openpty failed" were indistinguishable, which is the single most common thing a
// user actually needs to know when a tab won't open.
//
// Thread-local rather than global, for the same reason errno is: two tabs can be spawning
// concurrently, and a global would let one overwrite the other's message. The managed caller
// reads it on the same thread that made the failing call, which is how RustPtySession works.
std::thread_local! {
    static LAST_ERROR: std::cell::RefCell<Option<String>> = const { std::cell::RefCell::new(None) };
}

fn set_last_error(message: impl Into<String>) {
    LAST_ERROR.with(|slot| *slot.borrow_mut() = Some(message.into()));
}

fn clear_last_error() {
    LAST_ERROR.with(|slot| *slot.borrow_mut() = None);
}

/// Copies the calling thread's most recent failure message into `buffer` as NUL-terminated UTF-8
/// and returns the number of bytes written, excluding the NUL. Returns 0 when there is nothing to
/// report, and -1 on invalid arguments.
///
/// The message is left in place, so it can be read more than once; the next `pty_spawn*` call on
/// this thread clears it.
///
/// # Safety
///
/// `buffer` must be null or point to at least `len` writable bytes. Null and non-positive `len`
/// are rejected rather than dereferenced.
// Suppressed rather than inherited: every other export in this file trips the same lint (it is
// inherent to a C ABI that takes pointers), but that is a pre-existing baseline of 8 and this
// annotation keeps a new export from growing it. Cleaning up the other 8 is its own change.
#[allow(clippy::not_unsafe_ptr_arg_deref)]
#[unsafe(no_mangle)]
pub extern "C" fn pty_last_error(buffer: *mut c_char, len: c_int) -> c_int {
    ffi_guard(-1, || {
        if buffer.is_null() || len <= 1 {
            // len == 1 leaves room for the NUL only, which cannot convey anything.
            return -1;
        }

        LAST_ERROR.with(|slot| {
            let borrowed = slot.borrow();
            let Some(message) = borrowed.as_deref() else {
                unsafe { *buffer = 0 };
                return 0;
            };

            let capacity = (len - 1) as usize;
            let bytes = message.as_bytes();
            // Truncate on a char boundary: a half-written multi-byte sequence would decode to
            // U+FFFD on the managed side, and the path/command names in these messages are
            // exactly the sort of thing that contains non-ASCII.
            let mut take = bytes.len().min(capacity);
            while take > 0 && !message.is_char_boundary(take) {
                take -= 1;
            }

            unsafe {
                std::ptr::copy_nonoverlapping(bytes.as_ptr(), buffer as *mut u8, take);
                *buffer.add(take) = 0;
            }
            take as c_int
        })
    })
}

/// Runs an FFI body, converting any panic into `on_panic` instead of unwinding
/// across the C boundary (undefined behavior). Asserted unwind-safe: FFI bodies
/// operate on raw pointers owned by the caller.
fn ffi_guard<R>(on_panic: R, body: impl FnOnce() -> R) -> R {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(value) => value,
        Err(_) => on_panic,
    }
}

// Structure to hold the PTY session state
pub struct PtyState {
    pub reader: Mutex<Box<dyn Read + Send>>,
    pub writer: Mutex<Box<dyn Write + Send>>,
    #[cfg(windows)]
    pub h_pc: Mutex<Option<windows_sys::Win32::System::Console::HPCON>>,
    #[cfg(windows)]
    pub h_process: Mutex<Option<windows_sys::Win32::Foundation::HANDLE>>,
    pub master: Mutex<Option<Box<dyn portable_pty::MasterPty + Send>>>,
    pub child: Mutex<Option<Box<dyn portable_pty::Child + Send>>>,
    // OS thread id of the thread currently blocked in pty_read's native ReadFile
    // (Windows portable path), or 0. pty_cancel_read uses it with
    // CancelSynchronousIo to unblock the read — killing the child / dropping the
    // master does NOT close the cloned reader handle on this path.
    #[cfg(windows)]
    pub read_thread_id: AtomicU32,
    // Unix: pty_read waits on the master and on this pipe's read end before it reads, and
    // pty_cancel_read writes a byte to it (#548). Killing the child alone cannot end the read
    // while anything else holds the terminal open - a background job that ignores SIGHUP keeps
    // the slave, so the master never reports EOF and the read blocks until that job exits.
    #[cfg(unix)]
    pub cancel: CancelPipe,
    // The master's descriptor, for that wait: the reader is a duplicate of it, so they are ready
    // together. Owned by `master`, which lives as long as this state - and a pty_read holds the
    // state for as long as it waits.
    #[cfg(unix)]
    pub master_fd: std::os::fd::RawFd,
    // A read that `top_up` took from the master and did not join to the chunk it was gathering: the
    // next pty_read returns it, as the chunk of its own it would have been. Only the reading thread
    // touches it, under the reader's lock; the mutex is for the compiler.
    #[cfg(unix)]
    pub carried: Mutex<Vec<u8>>,
}

/// The pipe that ends a waiting pty_read (#548). Once written it stays readable: a cancelled session
/// reads nothing more.
#[cfg(unix)]
pub struct CancelPipe {
    read_end: std::os::fd::OwnedFd,
    write_end: std::os::fd::OwnedFd,
    // NOT_CANCELLED, or how much of what the master held when the read was first cancelled is still
    // to be read: a cancelled read drains that and no more (codex review of #577). Draining until the
    // master runs dry would never end while a job keeps writing to the terminal.
    drain_left: std::sync::atomic::AtomicU64,
}

#[cfg(unix)]
const NOT_CANCELLED: u64 = u64::MAX;

#[cfg(unix)]
impl CancelPipe {
    fn new() -> std::io::Result<Self> {
        use std::os::fd::FromRawFd;
        let mut fds = [0 as c_int; 2];
        // Close-on-exec, so no shell spawned later inherits it: atomically where pipe2 exists, so a
        // spawn on another thread cannot slip in between; macOS has no pipe2, and sets it just after.
        #[cfg(target_os = "linux")]
        let created = unsafe { libc::pipe2(fds.as_mut_ptr(), libc::O_CLOEXEC) };
        #[cfg(not(target_os = "linux"))]
        let created = unsafe { libc::pipe(fds.as_mut_ptr()) };
        if created != 0 {
            return Err(std::io::Error::last_os_error());
        }
        // Owned at once, so an error below still closes both.
        let (read_end, write_end) =
            unsafe { (std::os::fd::OwnedFd::from_raw_fd(fds[0]), std::os::fd::OwnedFd::from_raw_fd(fds[1])) };
        #[cfg(not(target_os = "linux"))]
        for fd in fds {
            if unsafe { libc::fcntl(fd, libc::F_SETFD, libc::FD_CLOEXEC) } != 0 {
                return Err(std::io::Error::last_os_error());
            }
        }
        // The write end never blocks: one byte is all a cancel needs, and a full pipe is cancelled already.
        if unsafe { libc::fcntl(fds[1], libc::F_SETFL, libc::O_NONBLOCK) } != 0 {
            return Err(std::io::Error::last_os_error());
        }
        Ok(Self { read_end, write_end, drain_left: std::sync::atomic::AtomicU64::new(NOT_CANCELLED) })
    }

    /// Cancels the read, which may still drain `waiting` bytes - what the master holds now. Only the
    /// first cancel sets that: a later one cannot extend the drain.
    fn cancel(&self, waiting: usize) {
        use std::os::fd::AsRawFd;
        let _ = self.drain_left.compare_exchange(
            NOT_CANCELLED,
            waiting as u64,
            std::sync::atomic::Ordering::SeqCst,
            std::sync::atomic::Ordering::SeqCst,
        );
        let byte = 1u8;
        // EAGAIN means the pipe is full, so it is readable already. A signal that interrupts the write
        // before the byte went through (EINTR) is retried: unwritten, the waiting read would not wake
        // (codex review of #577).
        loop {
            let written = unsafe { libc::write(self.write_end.as_raw_fd(), (&byte as *const u8).cast(), 1) };
            if written >= 0 || std::io::Error::last_os_error().kind() != std::io::ErrorKind::Interrupted {
                break;
            }
        }
    }

    /// What is left of the drain a read may take, `None` before a cancel. A read that began before the
    /// cancel is not counted against it (`drained`): the cancel measured the master after that read
    /// took its bytes (codex review of #577).
    fn allowance(&self) -> Option<usize> {
        match self.drain_left.load(std::sync::atomic::Ordering::SeqCst) {
            NOT_CANCELLED => None,
            left => Some(left as usize),
        }
    }

    /// Counts `n` bytes, read by a read that began after the cancel, against the drain.
    fn drained(&self, n: usize) {
        let _ = self.drain_left.fetch_update(
            std::sync::atomic::Ordering::SeqCst,
            std::sync::atomic::Ordering::SeqCst,
            |left| (left != NOT_CANCELLED).then(|| left.saturating_sub(n as u64)),
        );
    }
}

/// How many bytes the master holds right now: what a cancel lets the read drain. 0 if unknown.
///
/// macOS asks with TIOCOUTQ, not FIONREAD. Master and slave share one tty there, and FIONREAD on
/// either end counts that tty's input queue - what was written to the master and the slave has not
/// read yet. With the shell's output waiting it says 0, and a cancelled read then dropped that
/// output. What the master reads is the tty's output queue, which TIOCOUTQ counts.
#[cfg(unix)]
fn bytes_waiting(master: std::os::fd::RawFd) -> usize {
    #[cfg(target_os = "macos")]
    let request = libc::TIOCOUTQ;
    #[cfg(not(target_os = "macos"))]
    let request = libc::FIONREAD;
    let mut waiting: c_int = 0;
    if unsafe { libc::ioctl(master, request, &mut waiting) } == 0 && waiting > 0 {
        waiting as usize
    } else {
        0
    }
}

#[cfg(unix)]
enum ReadWait {
    Ready,
    Cancelled,
}

/// One read of the master that does not block: the drain a cancel allows on macOS (codex and
/// coderabbit review of #1167). What the cancel counted may not be there to read: a read that began
/// before the cancel takes those bytes uncounted, and TIOCOUTQ counts output that flow control is
/// holding back - even output select just called readable, if a job stops it in between. A blocking
/// read would then not end while a job holds the terminal. With nothing to read this is `Ok(0)`,
/// and the cancelled read ends as at EOF; so it is if the master cannot be made non-blocking.
///
/// The writer shares the master's flags, so they go back at once: a write still waits for room,
/// except one that begins in the moment of the read, and the cancel has killed the shell it would
/// be for.
#[cfg(target_os = "macos")]
fn read_without_blocking<R: Read + ?Sized>(
    master: std::os::fd::RawFd,
    reader: &mut R,
    buf: &mut [u8],
) -> std::io::Result<usize> {
    let flags = unsafe { libc::fcntl(master, libc::F_GETFL) };
    if flags < 0 || unsafe { libc::fcntl(master, libc::F_SETFL, flags | libc::O_NONBLOCK) } != 0 {
        return Ok(0);
    }
    let read = reader.read(buf);
    unsafe { libc::fcntl(master, libc::F_SETFL, flags) };
    match read {
        Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => Ok(0),
        read => read,
    }
}

/// Waits until `master` has something to read (data, EOF or an error - read() tells which) or the
/// read was cancelled. The master comes first: what it held when the cancel came is still read (its
/// allowance, `CancelPipe::allowance`), since the exit watcher cancels a moment after the shell exits
/// and the shell's last output may still be waiting (codex and coderabbit review of #577).
#[cfg(all(unix, not(target_os = "macos")))]
fn wait_for_read(master: std::os::fd::RawFd, cancel: &CancelPipe) -> std::io::Result<ReadWait> {
    use std::os::fd::AsRawFd;
    let mut fds = [
        libc::pollfd { fd: cancel.read_end.as_raw_fd(), events: libc::POLLIN, revents: 0 },
        libc::pollfd { fd: master, events: libc::POLLIN, revents: 0 },
    ];
    loop {
        if unsafe { libc::poll(fds.as_mut_ptr(), fds.len() as libc::nfds_t, -1) } < 0 {
            let err = std::io::Error::last_os_error();
            if err.kind() == std::io::ErrorKind::Interrupted {
                continue;
            }
            return Err(err);
        }
        if fds[1].revents != 0 {
            return Ok(ReadWait::Ready);
        }
        if fds[0].revents != 0 {
            return Ok(ReadWait::Cancelled);
        }
    }
}

/// The first descriptor select(2) cannot take.
#[cfg(target_os = "macos")]
fn select_range() -> c_int {
    // A test seam: a read on the test's own thread is past the range without a descriptor that
    // high, which the host's limits may not allow.
    #[cfg(test)]
    if let Some(range) = TEST_SELECT_RANGE.with(std::cell::Cell::get) {
        return range;
    }
    libc::FD_SETSIZE as c_int
}

#[cfg(all(test, target_os = "macos"))]
std::thread_local! {
    static TEST_SELECT_RANGE: std::cell::Cell<Option<c_int>> = const { std::cell::Cell::new(None) };
}

/// macOS: poll(2) does not support devices, and a pty master is one; select(2) does. A descriptor
/// past select's range gets no wait: its read is the plain blocking read, as before #548, and a
/// cancel does not end one that has begun. A read that begins after the cancel does not block there
/// either, since the drain a cancel allows is non-blocking on macOS (`read_without_blocking`).
#[cfg(target_os = "macos")]
fn wait_for_read(master: std::os::fd::RawFd, cancel: &CancelPipe) -> std::io::Result<ReadWait> {
    use std::os::fd::AsRawFd;
    let cancel_fd = cancel.read_end.as_raw_fd();
    let select_range = select_range();
    if master >= select_range || cancel_fd >= select_range {
        return Ok(ReadWait::Ready);
    }
    loop {
        let mut readable: libc::fd_set = unsafe { std::mem::zeroed() };
        unsafe {
            libc::FD_ZERO(&mut readable);
            libc::FD_SET(cancel_fd, &mut readable);
            libc::FD_SET(master, &mut readable);
        }
        let nfds = master.max(cancel_fd) + 1;
        let rc = unsafe {
            libc::select(nfds, &mut readable, std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut())
        };
        if rc < 0 {
            let err = std::io::Error::last_os_error();
            if err.kind() == std::io::ErrorKind::Interrupted {
                continue;
            }
            return Err(err);
        }
        if unsafe { libc::FD_ISSET(master, &readable) } {
            return Ok(ReadWait::Ready);
        }
        if unsafe { libc::FD_ISSET(cancel_fd, &readable) } {
            return Ok(ReadWait::Cancelled);
        }
    }
}

/// How long a read that already holds bytes waits for the next ones before it returns.
#[cfg(unix)]
const TOP_UP_GAP: std::time::Duration = std::time::Duration::from_micros(30);

/// The longest a read keeps gathering after its first bytes, whatever keeps arriving.
#[cfg(unix)]
const TOP_UP_LIMIT: std::time::Duration = std::time::Duration::from_micros(500);

/// The most a macOS pty master hands over in one read, whatever the room.
#[cfg(unix)]
const MASTER_READ: usize = 1024;

/// The longest a wait for output takes when the output was there already: the call itself, with
/// room for a thread that was slow to come back from it.
#[cfg(unix)]
const WAS_WAITING: std::time::Duration = std::time::Duration::from_micros(20);

/// Whether a full read is part of a burst, going by how long the wait before it took.
///
/// A full read alone does not say so: a program that writes a kibibyte now and then fills a read
/// each time. What tells a burst from that is which side is ahead. If the output was waiting
/// when the read was asked for, the program is writing faster than this side reads, and the
/// master will be refilled within microseconds: worth the wait for it. If the read had to wait
/// for the output, the next write is as far off as this one was, and a look for it would only spin.
#[cfg(unix)]
fn is_a_burst(waited: std::time::Duration) -> bool {
    waited < WAS_WAITING
}

/// Whether a read may hold the end of a control string: BEL, ST as a C1 byte (bare, or as the
/// second byte of its UTF-8 form), or ST as ESC `\`. A read that ends in ESC, or begins with `\`,
/// may hold one half of that pair, with the other half in the read beside it.
///
/// Errs towards yes, and knows nothing more of the output than this: a backslash that opens a read
/// and the continuation byte 0x9C of other UTF-8 characters count as well.
#[cfg(unix)]
fn may_end_a_control_string(read: &[u8]) -> bool {
    let has = |byte: u8, from: usize| -> Option<usize> {
        let rest = &read[from..];
        let found = unsafe { libc::memchr(rest.as_ptr().cast(), c_int::from(byte), rest.len()) };
        (!found.is_null()).then(|| from + (found as usize - rest.as_ptr() as usize))
    };
    if read.first() == Some(&b'\\') || has(0x07, 0).is_some() || has(0x9c, 0).is_some() {
        return true;
    }
    let mut from = 0;
    while let Some(esc) = has(0x1b, from) {
        match read.get(esc + 1) {
            None | Some(b'\\') => return true,
            Some(_) => from = esc + 1,
        }
    }
    false
}

/// Puts the master's flags back when a top-up ends, however it ends.
#[cfg(unix)]
struct RestoreFlags {
    fd: std::os::fd::RawFd,
    flags: c_int,
}

#[cfg(unix)]
impl Drop for RestoreFlags {
    fn drop(&mut self) {
        unsafe { libc::fcntl(self.fd, libc::F_SETFL, self.flags) };
    }
}

/// After a full read took `filled` bytes, keeps taking what the master has until `buf` has no room
/// for another full read, a read comes back short, nothing has arrived for `TOP_UP_GAP`,
/// `TOP_UP_LIMIT` has passed, or the read is cancelled. Returns the new count.
///
/// A macOS pty hands over at most 1024 bytes a read, and the writer refills it only once it is
/// drained, within a few microseconds. Returning each of those to the caller made every kibibyte of
/// a flood pay for a `select`, a wake-up of the consumer and a queue hand-off, and that, not
/// parsing, set the ceiling on throughput.
///
/// Only a burst is gathered: the read before must have been a full one that was waiting when it
/// was asked for (`is_a_burst`, which `pty_read` decides), and a short one ends the gathering. A
/// read that leaves the master with less than it can hand over is the end of what was written, a
/// line of a log or the echo of a keystroke, and goes back at once: no wait for more and no looking
/// for it, which for output that comes a piece at a time would cost a spin per piece.
/// After a full read the wait for the refill is at most `TOP_UP_GAP`, and a steady flood is handed
/// over at least every `TOP_UP_LIMIT`.
///
/// Never blocks, and so never holds back the bytes already taken: its reads are non-blocking. Asking
/// first whether the master is readable would not do. Output can be stopped or flushed between the
/// answer and the read (a job that stops the terminal, an interrupt that discards what is waiting),
/// and a blocking read would then sit on those bytes until more output came (`read_without_blocking`
/// has the same reason).
///
/// The master's flags are the writer's too, and a write that began while they say non-blocking
/// would fail where it should wait for room - a paste into a busy terminal would lose text. So the
/// flags change only while this holds `writer`, the lock every write holds from start to end: no
/// write is in flight when they change and none begins until they are back. With a write in flight
/// there is no top-up; the bytes in hand go back as they are.
///
/// A read that could end a control string (`may_end_a_control_string`) is never joined to another,
/// before it or after it. A read is one chunk to everything downstream, and some of it goes by
/// chunks where a control string ends: the mux stages a bounded number of Kitty file transfers for
/// one chunk, and the parser gives back the room of images a clear retired only once a chunk is
/// done, so an image that ends in the chunk of the clear before it finds no room. Such a read is
/// therefore the chunk it would have been alone: if it comes first nothing is gathered after it,
/// and if it comes while gathering it is set aside in `carried`, whole, for the next `pty_read` to
/// return. Plain output and output with only CSI sequences, which is what a flood is made of, is
/// joined freely.
///
/// A read is joined whole or not at all: none is made into less room than the master may fill
/// (`MASTER_READ`). Taking only the head of what waited would leave its tail to arrive with
/// whatever came next, as one read that never was.
///
/// macOS only (`pty_read`). Elsewhere a read already returns all that is waiting, up to the caller's
/// buffer, so there is nothing to join and no read that would be sure to fit.
///
/// An error or EOF met while gathering is left for the next read to report; the bytes already taken
/// are returned first.
#[cfg(unix)]
fn top_up<W: ?Sized>(
    master: std::os::fd::RawFd,
    cancel: &CancelPipe,
    writer: &Mutex<W>,
    reader: &mut dyn Read,
    buf: &mut [u8],
    filled: usize,
    carried: &mut Vec<u8>,
) -> usize {
    let started = std::time::Instant::now();
    top_up_with(master, cancel, writer, reader, buf, filled, carried, MASTER_READ, &mut || started.elapsed())
}

/// `top_up`, with the size of a full read and the clock given: the tests pass a read small enough
/// for a small buffer and a clock that does not depend on how the test thread is scheduled.
#[cfg(unix)]
#[allow(clippy::too_many_arguments)]
fn top_up_with<W: ?Sized>(
    master: std::os::fd::RawFd,
    cancel: &CancelPipe,
    writer: &Mutex<W>,
    reader: &mut dyn Read,
    buf: &mut [u8],
    mut filled: usize,
    carried: &mut Vec<u8>,
    full_read: usize,
    elapsed: &mut dyn FnMut() -> std::time::Duration,
) -> usize {
    if filled < full_read || buf.len() - filled < full_read || may_end_a_control_string(&buf[..filled]) {
        return filled;
    }
    let Ok(_no_write_begins) = writer.try_lock() else {
        return filled;
    };
    let flags = unsafe { libc::fcntl(master, libc::F_GETFL) };
    if flags < 0 || unsafe { libc::fcntl(master, libc::F_SETFL, flags | libc::O_NONBLOCK) } != 0 {
        return filled;
    }
    let _restore = RestoreFlags { fd: master, flags };

    let mut last = std::time::Duration::ZERO;
    while buf.len() - filled >= full_read && cancel.allowance().is_none() {
        match reader.read(&mut buf[filled..]) {
            Ok(n) if n > 0 => {
                let read = &buf[filled..filled + n];
                if may_end_a_control_string(read) {
                    carried.extend_from_slice(read);
                    break;
                }
                filled += n;
                last = elapsed();
                if n < full_read || last >= TOP_UP_LIMIT {
                    break;
                }
            }
            Err(e) if matches!(e.kind(), std::io::ErrorKind::WouldBlock | std::io::ErrorKind::Interrupted) => {
                let now = elapsed();
                if now.saturating_sub(last) >= TOP_UP_GAP || now >= TOP_UP_LIMIT {
                    break;
                }
                std::hint::spin_loop();
            }
            _ => break,
        }
    }
    filled
}

// Tokenize an argument string the way a POSIX-ish shell would: split on
// whitespace, but keep a double-quoted region as a single token and drop
// the surrounding quotes. Backslash escapes inside quotes are passed
// through (Windows paths use backslashes that should remain literal).
// Good enough for CommandBuilder's argv-style consumption -- we are not
// running a real shell here, just rebuilding argv from the test caller's
// pre-formatted argument string.
fn split_args(input: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut current = String::new();
    let mut in_quotes = false;
    let mut started = false;
    for ch in input.chars() {
        if in_quotes {
            if ch == '"' {
                in_quotes = false;
            } else {
                current.push(ch);
            }
        } else if ch == '"' {
            in_quotes = true;
            started = true;
        } else if ch.is_whitespace() {
            if started {
                out.push(std::mem::take(&mut current));
                started = false;
            }
        } else {
            current.push(ch);
            started = true;
        }
    }
    if started {
        out.push(current);
    }
    out
}

fn parse_env_overrides(envs: *const c_char) -> Vec<(String, String)> {
    if envs.is_null() {
        return Vec::new();
    }
    let raw = unsafe { CStr::from_ptr(envs).to_string_lossy() };
    let mut out = Vec::new();
    // Wire format: newline-separated KEY=VALUE pairs. Lines without '=' are
    // skipped. Values may contain '=' (only the first one splits).
    for line in raw.split('\n') {
        if line.is_empty() {
            continue;
        }
        if let Some((k, v)) = line.split_once('=') {
            out.push((k.to_string(), v.to_string()));
        }
    }
    out
}

/// Reported when a spawn is asked to run nothing.
///
/// Worth spelling out because the OS-level symptom is actively misleading. On Windows,
/// portable-pty resolves the program name by joining it onto each `%PATH%` entry and taking
/// the first candidate that *exists* (`cmdbuilder.rs::search_path`) -- and joining an empty
/// name onto a directory yields that directory, which exists. `CreateProcessW` is then asked
/// to execute a folder and fails with `Access is denied. (os error 5)`, naming a `%PATH%`
/// entry the caller never mentioned. Refuse before that happens, and say so.
const EMPTY_COMMAND_ERROR: &str =
    "cmd was empty: refusing to spawn. An empty program name resolves to the first PATH \
     directory, which the OS then rejects with a misleading 'Access is denied'.";

/// `Some(reason)` when the command cannot be spawned as given, `None` to attempt it.
///
/// Whitespace counts as empty: `CommandBuilder::new("  ")` is no more runnable than
/// `CommandBuilder::new("")`, and a stray space is exactly what a hand-edited settings or
/// session file produces.
fn reject_unspawnable_command(cmd: &str) -> Option<&'static str> {
    if cmd.trim().is_empty() {
        Some(EMPTY_COMMAND_ERROR)
    } else {
        None
    }
}

/// Decide whether to bypass the Windows `PSEUDOCONSOLE_PASSTHROUGH` spawn path.
///
/// Passthrough silently drops a child's direct stdout writes (e.g. PowerShell 7's
/// VT prompt) when the host process has no real console -- which is always the case
/// for the GUI (WinExe) app, leaving pwsh tabs blank. Skip it then so we take the
/// portable-pty path whose pipe captures all child output. `env_opt_out` is the
/// explicit `NTILDE_PTY_NO_PASSTHROUGH` override and always wins.
fn should_skip_passthrough(env_opt_out: bool, has_real_console: bool) -> bool {
    env_opt_out || !has_real_console
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_spawn(
    cmd: *const c_char,
    args: *const c_char,
    cwd: *const c_char,
    cols: u16,
    rows: u16,
) -> *mut PtyState {
    ffi_guard(std::ptr::null_mut(), || {
        pty_spawn_impl(cmd, args, cwd, cols, rows, &[], false)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_spawn_with_envs(
    cmd: *const c_char,
    args: *const c_char,
    cwd: *const c_char,
    cols: u16,
    rows: u16,
    envs: *const c_char,
) -> *mut PtyState {
    ffi_guard(std::ptr::null_mut(), || {
        let overrides = parse_env_overrides(envs);
        pty_spawn_impl(cmd, args, cwd, cols, rows, &overrides, false)
    })
}

/// `force_portable` is a test seam. Only the portable-pty path owns a `portable_pty::Child`, and
/// that is the path whose teardown #120 item 2 is about; the ConPTY passthrough path instead ends
/// its child as a side effect of ClosePseudoConsole. Whether a test run takes the passthrough path
/// depends on whether the runner has a real console, which is not something a test should depend
/// on - and steering it through NTILDE_PTY_NO_PASSTHROUGH would mutate process-wide env while other
/// spawn tests run in parallel.
fn pty_spawn_impl(
    cmd: *const c_char,
    args: *const c_char,
    cwd: *const c_char,
    cols: u16,
    rows: u16,
    extra_envs: &[(String, String)],
    force_portable: bool,
) -> *mut PtyState {
    // Any message from a previous attempt on this thread is stale from here on.
    clear_last_error();

    let cmd_str = unsafe {
        if cmd.is_null() {
            set_last_error("cmd was null");
            return std::ptr::null_mut();
        }
        CStr::from_ptr(cmd).to_string_lossy()
    };
    // Before either spawn path: both the ConPTY passthrough and portable-pty build a command
    // line from this string, and neither treats "nothing to run" as an error of its own.
    if let Some(reason) = reject_unspawnable_command(cmd_str.as_ref()) {
        set_last_error(reason);
        return std::ptr::null_mut();
    }
    let args_str = unsafe {
        if args.is_null() {
            None
        } else {
            Some(CStr::from_ptr(args).to_string_lossy())
        }
    };
    let cwd_str = unsafe {
        if cwd.is_null() {
            None
        } else {
            Some(CStr::from_ptr(cwd).to_string_lossy())
        }
    };

    #[cfg(windows)]
    {
        // PSEUDOCONSOLE_PASSTHROUGH silently swallows the child's stdout when the
        // host has no real console -- which is always true for the GUI (WinExe) app
        // and the xunit test runner, leaving e.g. pwsh 7 tabs blank. Take the
        // portable-pty path in that case. NTILDE_PTY_NO_PASSTHROUGH stays as an
        // explicit override.
        let env_opt_out = std::env::var("NTILDE_PTY_NO_PASSTHROUGH")
            .map(|v| v == "1" || v.eq_ignore_ascii_case("true"))
            .unwrap_or(false);
        let skip_passthrough = force_portable
            || should_skip_passthrough(env_opt_out, win32::host_has_real_console());
        if !skip_passthrough {
            let attempt = win32::spawn_with_passthrough(
                cmd_str.as_ref(),
                args_str.as_ref().map(|s| s.as_ref()),
                cwd_str.as_ref().map(|s| s.as_ref()),
                cols,
                rows,
                extra_envs,
            );
            // A passthrough failure is not fatal - we fall through to portable-pty below - so
            // record it as context rather than as the error. If the fallback also fails its
            // message replaces this one, which is the more useful of the two.
            if let Err(ref err) = attempt {
                set_last_error(format!("ConPTY passthrough spawn failed: {err}"));
            }
            if let Ok((reader, writer, h_pc, h_process)) = attempt {
                clear_last_error();
                let state = PtyState {
                    reader: Mutex::new(reader),
                    writer: Mutex::new(writer),
                    h_pc: Mutex::new(Some(h_pc)),
                    h_process: Mutex::new(Some(h_process)),
                    master: Mutex::new(None),
                    child: Mutex::new(None),
                    #[cfg(windows)]
                    read_thread_id: AtomicU32::new(0),
                };
                return Arc::into_raw(Arc::new(state)) as *mut PtyState;
            }
        }
    }

    // Fallback to portable-pty
    let system = NativePtySystem::default();
    let size = PtySize {
        rows,
        cols,
        pixel_width: 0,
        pixel_height: 0,
    };

    let pair = match system.openpty(size) {
        Ok(p) => p,
        Err(e) => {
            set_last_error(format!("openpty failed: {e}"));
            return std::ptr::null_mut();
        }
    };

    let mut cmd_builder = CommandBuilder::new(cmd_str.as_ref());
    if let Some(a) = args_str {
        // Plain split_whitespace would keep the surrounding " on a quoted
        // path like `--rcfile "C:\path with space\foo"`, which then breaks
        // the child (it tries to open a literal `"C:\path…` file). Parse
        // the argument string respecting double quotes so the child sees
        // the same argv it would from a shell.
        for arg in split_args(a.as_ref()) {
            if !arg.is_empty() {
                cmd_builder.arg(arg);
            }
        }
    }
    // Borrowed, not moved: the spawn failure message below names the cwd.
    if let Some(c) = cwd_str.as_ref() {
        if !c.is_empty() {
            cmd_builder.cwd(c.as_ref());
        }
    }
    cmd_builder.env("TERM", "xterm-256color");
    cmd_builder.env("COLORTERM", "truecolor");
    cmd_builder.env("TERM_PROGRAM", "Ntilde");
    // Inherit the user's locale. Forcing LC_ALL/LANG=C put every child shell in the
    // ASCII locale (mangled non-ASCII filenames, broken multibyte readline input, no
    // Unicode line drawing), contradicting the UTF-8 pipeline on the managed side.
    // Only if no locale is present at all, fall back to a UTF-8 charmap (#153):
    // glibc has C.UTF-8; Darwin doesn't, but its BSD locale system accepts the
    // bare "UTF-8" charmap for LC_CTYPE (bash would warn on LANG=C.UTF-8 there).
    if !cfg!(windows) {
        let has_locale = ["LC_ALL", "LC_CTYPE", "LANG"]
            .iter()
            .any(|k| std::env::var_os(k).is_some_and(|v| !v.is_empty()));
        if !has_locale {
            if cfg!(target_os = "macos") {
                cmd_builder.env("LC_CTYPE", "UTF-8");
            } else {
                cmd_builder.env("LANG", "C.UTF-8");
            }
        }
    }
    // Caller-supplied overrides last so shell-integration providers
    // (e.g. zsh's ZDOTDIR) can override the baseline.
    for (k, v) in extra_envs {
        cmd_builder.env(k.as_str(), v.as_str());
    }

    // Before the spawn, so a failure here cannot leave a shell running that nothing tracks (codex
    // review of #577): dropping a portable_pty::Child does not end the process.
    #[cfg(unix)]
    let cancel = match CancelPipe::new() {
        Ok(pipe) => pipe,
        Err(e) => {
            set_last_error(format!("failed to create the PTY read's cancel pipe: {e}"));
            return std::ptr::null_mut();
        }
    };
    #[cfg(unix)]
    let master_fd = match pair.master.as_raw_fd() {
        Some(fd) => fd,
        None => {
            set_last_error("the PTY master has no file descriptor");
            return std::ptr::null_mut();
        }
    };
    // The thread that waits for a child pty_close could not wait out. Before the spawn as well: no
    // child is started that might later have nothing to reap it.
    #[cfg(unix)]
    if let Err(e) = reaper::start() {
        set_last_error(format!("failed to start the thread that reaps PTY children: {e}"));
        return std::ptr::null_mut();
    }

    let child = match pair.slave.spawn_command(cmd_builder) {
        Ok(c) => c,
        Err(e) => {
            // The overwhelmingly common real failure: a shell path that does not exist, or a cwd
            // that does not. Naming the command and cwd is the whole point of this channel.
            set_last_error(format!(
                "failed to spawn '{}'{}: {e}",
                cmd_str,
                cwd_str
                    .as_deref()
                    .filter(|c| !c.is_empty())
                    .map(|c| format!(" in '{c}'"))
                    .unwrap_or_default()
            ));
            return std::ptr::null_mut();
        }
    };

    let reader = match pair.master.try_clone_reader() {
        Ok(r) => r,
        Err(e) => {
            set_last_error(format!("failed to clone PTY reader: {e}"));
            return std::ptr::null_mut();
        }
    };
    let writer = match pair.master.take_writer() {
        Ok(w) => w,
        Err(e) => {
            set_last_error(format!("failed to take PTY writer: {e}"));
            return std::ptr::null_mut();
        }
    };

    let state = PtyState {
        reader: Mutex::new(reader),
        writer: Mutex::new(writer),
        #[cfg(windows)]
        h_pc: Mutex::new(None),
        #[cfg(windows)]
        h_process: Mutex::new(None),
        master: Mutex::new(Some(pair.master)),
        child: Mutex::new(Some(child)),
        #[cfg(windows)]
        read_thread_id: AtomicU32::new(0),
        #[cfg(unix)]
        cancel,
        #[cfg(unix)]
        master_fd,
        #[cfg(unix)]
        carried: Mutex::new(Vec::new()),
    };

    Arc::into_raw(Arc::new(state)) as *mut PtyState
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_create(cmd: *const c_char, cols: u16, rows: u16) -> *mut PtyState {
    ffi_guard(std::ptr::null_mut(), || {
        pty_spawn(cmd, std::ptr::null(), std::ptr::null(), cols, rows)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_read(state_ptr: *mut PtyState, buffer: *mut u8, len: c_int) -> c_int {
    ffi_guard(-1, || {
        if state_ptr.is_null() || buffer.is_null() || len < 0 {
            // Every -1 must leave a matching message. Returning without touching the channel
            // would leave whatever an earlier failure wrote in place, so a caller reading it
            // after this -1 would be told about an unrelated, older problem.
            set_last_error(format!(
                "pty_read called with invalid arguments: state={}, buffer={}, len={len}",
                if state_ptr.is_null() { "null" } else { "ok" },
                if buffer.is_null() { "null" } else { "ok" },
            ));
            return -1;
        }
        if len == 0 {
            return 0;
        }
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        let buf = unsafe { std::slice::from_raw_parts_mut(buffer, len as usize) };
        if let Ok(mut reader) = state.reader.lock() {
            #[cfg(windows)]
            state.read_thread_id.store(
                unsafe { windows_sys::Win32::System::Threading::GetCurrentThreadId() },
                Ordering::SeqCst,
            );
            // A read the last top-up set aside comes first, alone. It was taken from the master before
            // any cancel that has come since, so it is not counted against a cancel's allowance.
            #[cfg(unix)]
            if let Ok(mut carried) = state.carried.lock() {
                if !carried.is_empty() {
                    let n = carried.len().min(buf.len());
                    buf[..n].copy_from_slice(&carried[..n]);
                    carried.drain(..n);
                    return n as c_int;
                }
            }
            // Unix: read only once there is something to read, so a cancel can end the wait
            // (#548). A cancelled read reports EOF, as one the child's exit ends does. Once cancelled,
            // only what is left of the drain the cancel allowed, counted against it.
            #[cfg(unix)]
            let mut counted = false;
            #[cfg(unix)]
            let asked = std::time::Instant::now();
            #[cfg(unix)]
            let buf = match wait_for_read(state.master_fd, &state.cancel) {
                Ok(ReadWait::Ready) => match state.cancel.allowance() {
                    None => buf,
                    Some(0) => return 0,
                    Some(left) => {
                        counted = true;
                        let allowed = left.min(buf.len());
                        &mut buf[..allowed]
                    }
                },
                Ok(ReadWait::Cancelled) => return 0,
                Err(e) => {
                    set_last_error(format!("pty read failed: waiting for the master failed: {e}"));
                    return -1;
                }
            };
            #[cfg(unix)]
            let burst = is_a_burst(asked.elapsed());
            // macOS: the drain a cancel allows must not block, whatever the count said.
            #[cfg(target_os = "macos")]
            let read = if counted {
                read_without_blocking(state.master_fd, &mut **reader, buf)
            } else {
                reader.read(buf)
            };
            #[cfg(not(target_os = "macos"))]
            let read = reader.read(buf);
            let result = match read {
                Ok(n) => {
                    #[cfg(unix)]
                    if counted {
                        state.cancel.drained(n);
                    }
                    // A read the cancel is counting takes its allowance and no more; EOF has nothing to add.
                    // Only macOS hands a read over in pieces that are worth joining (`top_up`).
                    #[cfg(unix)]
                    let n = if counted || n == 0 || !burst || !cfg!(target_os = "macos") {
                        n
                    } else {
                        match state.carried.lock() {
                            Ok(mut carried) => {
                                top_up(state.master_fd, &state.cancel, &state.writer, &mut *reader, buf, n, &mut carried)
                            }
                            Err(_) => n,
                        }
                    };
                    n as c_int
                }
                Err(e) => {
                    // pty_read still collapses every failure to -1, because the managed read loop
                    // treats the code as opaque and retries a bounded number of times either way.
                    // Recording *why* is what was missing: a permanently failing handle used to
                    // report nothing at all, so a frozen tab had no explanation anywhere (#107
                    // recorded this as blocked on #120's error channel).
                    set_last_error(format!("pty read failed: {e}"));
                    -1
                }
            };
            #[cfg(windows)]
            state.read_thread_id.store(0, Ordering::SeqCst);
            result
        } else {
            set_last_error("pty read failed: reader lock poisoned");
            -1
        }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_write(state_ptr: *mut PtyState, buffer: *const u8, len: c_int) -> c_int {
    ffi_guard(-1, || {
        if state_ptr.is_null() || buffer.is_null() || len < 0 {
            // Same contract as pty_read: a -1 never leaves a stale message behind.
            set_last_error(format!(
                "pty_write called with invalid arguments: state={}, buffer={}, len={len}",
                if state_ptr.is_null() { "null" } else { "ok" },
                if buffer.is_null() { "null" } else { "ok" },
            ));
            return -1;
        }
        if len == 0 {
            return 0;
        }
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        let buf = unsafe { std::slice::from_raw_parts(buffer, len as usize) };
        if let Ok(mut writer) = state.writer.lock() {
            // write_all, not write: a single write into a nearly-full PTY pipe can be
            // partial, and the C# caller has no way to retry the remainder — large
            // pastes silently lost bytes (#168).
            match writer.write_all(buf) {
                Ok(()) => len,
                Err(e) => {
                    set_last_error(format!("pty write failed: {e}"));
                    -1
                }
            }
        } else {
            set_last_error("pty write failed: writer lock poisoned");
            -1
        }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_resize(state_ptr: *mut PtyState, cols: u16, rows: u16) -> c_int {
    ffi_guard(0, || {
        if state_ptr.is_null() || cols == 0 || rows == 0 {
            return 0;
        }
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        #[cfg(windows)]
        {
            if let Ok(h_pc_opt) = state.h_pc.lock() {
                if let Some(h_pc) = *h_pc_opt {
                    let size = windows_sys::Win32::System::Console::COORD {
                        X: cols as i16,
                        Y: rows as i16,
                    };
                    let result = unsafe {
                        windows_sys::Win32::System::Console::ResizePseudoConsole(h_pc, size)
                    };
                    return c_int::from(result >= 0);
                }
            }
        }

        if let Ok(master_opt) = state.master.lock() {
            if let Some(ref master) = *master_opt {
                let size = PtySize {
                    rows,
                    cols,
                    pixel_width: 0,
                    pixel_height: 0,
                };
                return c_int::from(master.resize(size).is_ok());
            }
        }
        0
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_get_pid(state_ptr: *mut PtyState) -> c_int {
    ffi_guard(-1, || {
        if state_ptr.is_null() {
            return -1;
        }
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        #[cfg(windows)]
        {
            if let Ok(h_process_opt) = state.h_process.lock() {
                if let Some(h_process) = *h_process_opt {
                    unsafe {
                        return windows_sys::Win32::System::Threading::GetProcessId(h_process) as c_int;
                    }
                }
            }
        }

        if let Ok(child_opt) = state.child.lock() {
            if let Some(ref child) = *child_opt {
                if let Some(pid) = child.process_id() {
                    return pid as c_int;
                }
            }
        }
        -1
    })
}

/// Non-blocking check for "has the child shell exited, and with what status".
///
/// Returns 1 and writes `out_code` when the child has exited, 0 while it is still
/// running, and -1 when the status cannot be determined (bad arguments, or a state
/// that owns neither a process handle nor a `Child`).
///
/// This exists because pipe EOF is NOT a reliable exit signal on Windows: with
/// ConPTY the output pipe stays open for as long as the console host lives, and the
/// host outlives its client shell. A session that watched only for EOF therefore
/// never noticed a shell exiting - it only noticed the host *crashing* (#313). The
/// caller polls this instead, so a clean `exit` and a killed shell are both seen,
/// with the shell's real status rather than an assumed 0.
///
/// # Safety
///
/// `state_ptr` must be null or a live pointer returned by `pty_spawn`, `pty_spawn_with_envs` or
/// `pty_create` that has not yet been passed to `pty_close`. `out_code` must be null or point to
/// a writable `c_int`; it is written only when 1 is returned. Either pointer being null returns
/// -1 without dereferencing.
/// The managed caller (`RustPtySession`) meets this through its `PtySafeHandle` and an `out int`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pty_try_get_exit_code(
    state_ptr: *mut PtyState,
    out_code: *mut c_int,
) -> c_int {
    ffi_guard(-1, || {
        if state_ptr.is_null() || out_code.is_null() {
            return -1;
        }
        // Clone the Arc without consuming the caller's ref (same idiom as pty_read).
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        #[cfg(windows)]
        {
            // ConPTY passthrough path: we hold the child's process handle directly.
            if let Ok(h_process_opt) = state.h_process.lock() {
                if let Some(h_process) = *h_process_opt {
                    unsafe {
                        use windows_sys::Win32::System::Threading::{
                            GetExitCodeProcess, WaitForSingleObject,
                        };
                        // Zero-timeout wait, not GetExitCodeProcess alone: a process may
                        // legitimately exit with 259 (STILL_ACTIVE), which would read as
                        // "still running" forever.
                        const WAIT_OBJECT_0: u32 = 0;
                        if WaitForSingleObject(h_process, 0) != WAIT_OBJECT_0 {
                            return 0;
                        }
                        let mut code: u32 = 0;
                        if GetExitCodeProcess(h_process, &mut code) == 0 {
                            return -1;
                        }
                        *out_code = code as c_int;
                        return 1;
                    }
                }
            }
        }

        // portable-pty path (every platform): try_wait() is non-blocking, so the child
        // lock is held only briefly and can never deadlock against pty_close.
        if let Ok(mut child_opt) = state.child.lock() {
            if let Some(child) = child_opt.as_mut() {
                return match child.try_wait() {
                    Ok(Some(status)) => {
                        unsafe {
                            *out_code = status.exit_code() as c_int;
                        }
                        1
                    }
                    Ok(None) => 0,
                    Err(_) => -1,
                };
            }
        }

        -1
    })
}

/// Unblock an in-flight `pty_read` so the caller's read thread can be joined.
///
/// The blocked read holds `state.reader`'s lock, so we must NEVER touch `reader`
/// here. We break the read from the other side, per platform/path:
///   * Windows passthrough: close the pseudoconsole (breaks the output pipe).
///   * Windows portable: the cloned reader handle is NOT closed by killing the
///     child or dropping the master, so cancel the blocking ReadFile directly via
///     CancelSynchronousIo against the recorded read thread.
///   * Unix: kill the child, and wake the read through the cancel pipe it waits on - killing
///     the child alone leaves it blocked while a background job holds the slave (#548).
/// Idempotent; safe to call before pty_close (it take()s the HPCON).
#[unsafe(no_mangle)]
pub extern "C" fn pty_cancel_read(state_ptr: *mut PtyState) {
    ffi_guard((), || {
        if state_ptr.is_null() {
            return;
        }
        // Clone the Arc without consuming the caller's ref (same idiom as pty_read).
        let state = unsafe {
            let arc = Arc::from_raw(state_ptr);
            let cloned = arc.clone();
            let _ = Arc::into_raw(arc);
            cloned
        };

        #[cfg(windows)]
        {
            // Passthrough: closing the pseudoconsole breaks the output pipe so the
            // in-flight ReadFile on h_out_read returns. take() => pty_close won't
            // double-close.
            if let Ok(mut h_pc_opt) = state.h_pc.lock() {
                if let Some(h_pc) = h_pc_opt.take() {
                    unsafe {
                        windows_sys::Win32::System::Console::ClosePseudoConsole(h_pc);
                    }
                }
            }

            // Portable: cancel the blocking ReadFile on the recorded read thread.
            // Retry within a bounded window to cover the race where the read has
            // not yet entered ReadFile (CancelSynchronousIo => ERROR_NOT_FOUND).
            use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_NOT_FOUND};
            use windows_sys::Win32::System::Threading::{OpenThread, THREAD_TERMINATE};
            use windows_sys::Win32::System::IO::CancelSynchronousIo;
            for _ in 0..100 {
                let tid = state.read_thread_id.load(Ordering::SeqCst);
                if tid == 0 {
                    // Not currently in a blocking read; brief wait then re-check.
                    std::thread::sleep(std::time::Duration::from_millis(10));
                    continue;
                }
                let h_thread = unsafe { OpenThread(THREAD_TERMINATE, 0, tid) };
                if h_thread == 0 {
                    break;
                }
                let cancelled = unsafe { CancelSynchronousIo(h_thread) };
                let last_err = unsafe { GetLastError() };
                unsafe { CloseHandle(h_thread) };
                if cancelled != 0 {
                    break; // an in-flight read was aborted
                }
                if last_err != ERROR_NOT_FOUND {
                    break; // unexpected; stop retrying
                }
                std::thread::sleep(std::time::Duration::from_millis(10));
            }
        }

        // Kill the child. On Unix this usually closes the slave so the master read returns
        // EOF; on Windows it reaps the child after the read has been cancelled.
        if let Ok(mut child_opt) = state.child.lock() {
            if let Some(child) = child_opt.as_mut() {
                kill_unless_waited_for(child.as_mut());
            }
        }

        // Unix: and end the read even if something else still holds the slave - a background job
        // that ignores SIGHUP does, and the master then never reports EOF (#548). The read returns,
        // its thread ends, and pty_close can close the master: the terminal goes, as in any other
        // terminal; the job keeps running without it. The read first drains what the master holds
        // now - the shell's last output - and no more, however much a job goes on writing.
        #[cfg(unix)]
        state.cancel.cancel(bytes_waiting(state.master_fd));
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pty_close(state_ptr: *mut PtyState) {
    ffi_guard((), || {
        if state_ptr.is_null() {
            return;
        }
        let state = unsafe { Arc::from_raw(state_ptr) };

        #[cfg(windows)]
        {
            if let Ok(mut h_pc_opt) = state.h_pc.lock() {
                if let Some(h_pc) = h_pc_opt.take() {
                    unsafe {
                        windows_sys::Win32::System::Console::ClosePseudoConsole(h_pc);
                    }
                }
            }
            if let Ok(mut h_process_opt) = state.h_process.lock() {
                if let Some(h_process) = h_process_opt.take() {
                    unsafe {
                        windows_sys::Win32::Foundation::CloseHandle(h_process);
                    }
                }
            }
        }

        // Kill the child here too, not only in pty_cancel_read (#120 item 2).
        //
        // portable_pty::Child follows std::process::Child: dropping it does *not* kill the
        // process, it just stops observing it. So the comment that "drop logic handles the rest"
        // was true for the reader, writer and master and false for the child. The normal teardown
        // path is safe because RustPtySession.Dispose calls pty_cancel_read first, but its
        // exception-unwind branch deliberately skips the cancel - and any other caller that
        // reaches pty_close directly orphans the shell.
        //
        // Idempotent: a child that has been waited for - one pty_cancel_read killed, or one that
        // exited by itself and was seen to by pty_try_get_exit_code - is not killed again.
        //
        // Taken out of the state, not borrowed: on Unix the child is waited for below, once the
        // state - and with it the master - is gone.
        let mut child = state.child.lock().ok().and_then(|mut child_opt| child_opt.take());
        if let Some(child) = child.as_mut() {
            kill_unless_waited_for(child.as_mut());
        }

        // The reader, writer and master go with the state. No pty_* call is in flight when the
        // managed side closes (its SafeHandle sees to that), so this is the last reference.
        drop(state);

        // Unix: and have the child waited for, or it stays a zombie for as long as this process
        // lives. kill() does not do it: it sends SIGHUP, looks for the exit for 200 ms, then sends
        // SIGKILL and returns. A child still running then is killed and never waited for - one that
        // ignores SIGHUP, and on macOS any child the terminal still holds unread output of, because
        // there a process does not finish exiting until that output is read or the master is
        // closed. Hence after the drop: before it, such a child would not be gone however long
        // anything waited.
        #[cfg(unix)]
        if let Some(child) = child {
            reap(child);
        }
    })
}

/// Kills the child, unless it has already been waited for.
///
/// A child that has been waited for has given its pid back, and the system may have handed that
/// pid to a process that has nothing to do with this session. portable-pty's Unix kill() does not
/// look first: it sends SIGHUP to the pid and only then asks whether the child has exited. And a
/// waited-for child is the usual case, not a rare one - when a shell exits by itself the managed
/// side learns of it from pty_try_get_exit_code, whose try_wait() is that wait, and calls
/// pty_cancel_read and pty_close afterwards.
///
/// try_wait() answers from the status the `Child` kept, so asking again waits for nothing. When
/// it says the child is still running, the kill that follows cannot miss: nothing else waits for
/// this child, so its pid stays its own until a try_wait() here sees the exit - a child that ends
/// in between is a zombie, and still holds the pid.
fn kill_unless_waited_for(child: &mut (dyn portable_pty::Child + Send)) {
    if matches!(child.try_wait(), Ok(Some(_))) {
        return;
    }
    let _ = child.kill();
}

/// Has a killed child waited for, so that it leaves the process table: here if it is already gone,
/// and by the reaper if not, within milliseconds of its going. The close does not wait for it. A
/// child can take its time over dying, or never die - one a signal could not be sent to, one stuck
/// in the kernel - and sessions are closed one after another when a daemon shuts down.
///
/// The `Child` is the only thing that waits on this pid, and it remembers the status once it has
/// it, so the pid is never waited for twice.
#[cfg(unix)]
fn reap(mut child: Box<dyn portable_pty::Child + Send>) {
    if !reaper::is_gone(&mut child) {
        reaper::leave(child);
    }
}

/// The children `pty_close` killed that were not gone yet when it looked, and the one thread that
/// waits for them.
///
/// One thread for all of them, looking at each in turn without blocking on any: a child that
/// never ends costs a look now and then, not a thread of its own, and does not keep the others
/// from being reaped. The children are kept here and not in the thread, so a thread that could
/// not be started loses none of them. It is started before the first session's child is, stays for
/// the life of the process, and sleeps while it holds no child. A session whose spawn finds no
/// thread and cannot start one fails, so no child of this library is ever without it.
#[cfg(unix)]
mod reaper {
    use std::sync::{Condvar, Mutex, MutexGuard, PoisonError};
    use std::time::Duration;

    type Child = Box<dyn portable_pty::Child + Send>;

    struct Waiting {
        children: Vec<Child>,
        thread_started: bool,
    }

    static WAITING: Mutex<Waiting> = Mutex::new(Waiting {
        children: Vec::new(),
        thread_started: false,
    });

    /// Signalled when a child is left, which ends the thread's sleep.
    static CHILD_LEFT: Condvar = Condvar::new();

    /// The first look comes this soon after a child is left; with children that stay, the looks
    /// thin out to one every `SLOWEST_LOOK`.
    const FIRST_LOOK: Duration = Duration::from_millis(2);
    const SLOWEST_LOOK: Duration = Duration::from_secs(1);

    /// True once the child has been waited for - here, or by something else, which is what ECHILD
    /// says. Any other error says nothing about the child: it is looked at again.
    pub fn is_gone(child: &mut Child) -> bool {
        match child.try_wait() {
            Ok(status) => status.is_some(),
            Err(e) => e.raw_os_error() == Some(libc::ECHILD),
        }
    }

    /// Starts the thread, unless it is running.
    pub fn start() -> std::io::Result<()> {
        let mut waiting = lock();
        if !waiting.thread_started {
            std::thread::Builder::new().name("PtyReap".to_string()).spawn(run)?;
            waiting.thread_started = true;
        }
        Ok(())
    }

    /// Leaves `child` to be waited for. The thread is running: the child's spawn saw to it.
    pub fn leave(child: Child) {
        lock().children.push(child);
        CHILD_LEFT.notify_one();
    }

    // Never joined, and never ends: it sleeps while there is no child to wait for.
    fn run() {
        let mut waiting = lock();
        let mut pause = FIRST_LOOK;
        loop {
            if waiting.children.is_empty() {
                waiting = CHILD_LEFT.wait(waiting).unwrap_or_else(PoisonError::into_inner);
                pause = FIRST_LOOK;
                continue;
            }

            let held = waiting.children.len();
            waiting = CHILD_LEFT
                .wait_timeout(waiting, pause)
                .unwrap_or_else(PoisonError::into_inner)
                .0;
            let arrived = waiting.children.len() > held;
            let held = waiting.children.len();
            waiting.children.retain_mut(|child| !is_gone(child));

            // Soon again while children come and go; less and less often for ones that stay.
            pause = if arrived || waiting.children.len() < held {
                FIRST_LOOK
            } else {
                (pause * 2).min(SLOWEST_LOOK)
            };
        }
    }

    // A panic while the lock was held leaves the list as it was: still the list.
    fn lock() -> MutexGuard<'static, Waiting> {
        WAITING.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

#[cfg(test)]
mod child_exit_tests {
    use super::*;
    use std::ffi::CString;

    /// Types `exit 3` at a real shell and polls pty_try_get_exit_code until it reports the
    /// exit with that status. This is the signal the managed side relies on instead of pipe
    /// EOF, which never arrives while the ConPTY host outlives its client (#313) — and it is
    /// the exact scenario from that bug: a shell ending because the user asked it to.
    ///
    /// The shell is driven by writing to it rather than by argv (`cmd.exe /c ...`), because
    /// portable-pty quotes every argument and a quoted `"/c"` makes cmd.exe ignore the
    /// switch and start interactively instead.
    #[test]
    fn reports_the_childs_real_exit_status() {
        #[cfg(windows)]
        let shell = "cmd.exe";
        #[cfg(not(windows))]
        let shell = "/bin/sh";

        let shell_c = CString::new(shell).unwrap();
        let state = pty_spawn(
            shell_c.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            80,
            24,
        );
        assert!(!state.is_null(), "spawn failed: {}", take_last_error_for_test());

        // Alive before we ask it to leave: this is what makes the assertion below meaningful
        // rather than "the status was 1 all along".
        let mut code: c_int = i32::MIN;
        assert_eq!(
            // SAFETY: `state` is live (spawned above, closed at the end) and `code` is a local.
            unsafe { pty_try_get_exit_code(state, &mut code) },
            0,
            "a freshly spawned shell must report as running"
        );

        // Drain output while we wait, and answer the one device report a real terminal must
        // answer. Without this the shell (Clink-hooked cmd.exe here) blocks forever on its
        // startup `ESC[6n` cursor-position query and never reads the `exit` below — the same
        // trap that silently stalls any PTY harness that only reads.
        let state_addr = state as usize;
        let reader = std::thread::spawn(move || {
            let sp = state_addr as *mut PtyState;
            let mut buf = [0u8; 4096];
            loop {
                let n = pty_read(sp, buf.as_mut_ptr(), buf.len() as c_int);
                if n <= 0 {
                    return;
                }
                if buf[..n as usize].windows(4).any(|w| w == b"\x1b[6n") {
                    let report = b"\x1b[1;1R";
                    let _ = pty_write(sp, report.as_ptr(), report.len() as c_int);
                }
            }
        });

        let command = b"exit 3\r\n";
        let written = pty_write(state, command.as_ptr(), command.len() as c_int);
        assert_eq!(written, command.len() as c_int, "failed to write to the shell");

        let mut status = 0;
        // Generous: a cold shell on a loaded CI box takes a while to start, read and exit.
        for _ in 0..300 {
            // SAFETY: as above.
            status = unsafe { pty_try_get_exit_code(state, &mut code) };
            if status == 1 {
                break;
            }
            assert_eq!(status, 0, "status must be 'running' until it is 'exited'");
            std::thread::sleep(std::time::Duration::from_millis(50));
        }

        assert_eq!(status, 1, "child never reported an exit");
        assert_eq!(code, 3, "the child's real status must be reported, not an assumed 0");

        // Idempotent: the watcher may poll again before the managed side tears down.
        let mut again: c_int = i32::MIN;
        // SAFETY: as above.
        assert_eq!(unsafe { pty_try_get_exit_code(state, &mut again) }, 1);
        assert_eq!(again, 3);

        // The pipe outlives the shell (that is the whole point), so the reader has to be
        // broken out of rather than waited on.
        pty_cancel_read(state);
        let _ = reader.join();
        pty_close(state);
    }

    #[test]
    fn rejects_null_arguments() {
        let mut code: c_int = 0;
        // SAFETY: a null state is part of the contract and is rejected before any dereference.
        assert_eq!(
            unsafe { pty_try_get_exit_code(std::ptr::null_mut(), &mut code) },
            -1
        );

        // A live state with a null out-pointer must not be written through.
        #[cfg(windows)]
        let cmd = "cmd.exe";
        #[cfg(not(windows))]
        let cmd = "/bin/sh";
        let cmd_c = CString::new(cmd).unwrap();
        let state = pty_spawn(cmd_c.as_ptr(), std::ptr::null(), std::ptr::null(), 80, 24);
        assert!(!state.is_null());
        // SAFETY: `state` is live; a null out-pointer is rejected before any write.
        assert_eq!(
            unsafe { pty_try_get_exit_code(state, std::ptr::null_mut()) },
            -1
        );
        pty_close(state);
    }

    /// Drains the thread-local channel so a spawn failure can be reported in the assert.
    fn take_last_error_for_test() -> String {
        let mut buf = vec![0i8; 512];
        let rc = pty_last_error(buf.as_mut_ptr() as *mut c_char, buf.len() as c_int);
        if rc <= 0 {
            return "<no native error recorded>".to_string();
        }
        let bytes: Vec<u8> = buf.iter().take_while(|b| **b != 0).map(|b| *b as u8).collect();
        String::from_utf8_lossy(&bytes).into_owned()
    }
}

#[cfg(test)]
mod last_error_tests {
    use super::*;
    use std::ffi::CString;

    /// Calls pty_last_error into a buffer of `capacity` and returns (rc, decoded string).
    fn read_last_error(capacity: usize) -> (c_int, String) {
        let mut buf = vec![0i8; capacity];
        let rc = pty_last_error(buf.as_mut_ptr() as *mut c_char, capacity as c_int);
        let bytes: Vec<u8> = buf.iter().take_while(|b| **b != 0).map(|b| *b as u8).collect();
        (rc, String::from_utf8_lossy(&bytes).into_owned())
    }

    #[test]
    fn reports_nothing_when_there_is_no_error() {
        clear_last_error();
        let (rc, message) = read_last_error(64);
        assert_eq!(rc, 0);
        assert!(message.is_empty());
    }

    #[test]
    fn rejects_invalid_arguments() {
        assert_eq!(pty_last_error(std::ptr::null_mut(), 64), -1);

        let mut buf = [0i8; 4];
        // A one-byte buffer holds the NUL and nothing else, so it cannot convey a message.
        assert_eq!(pty_last_error(buf.as_mut_ptr() as *mut c_char, 1), -1);
        assert_eq!(pty_last_error(buf.as_mut_ptr() as *mut c_char, 0), -1);
    }

    #[test]
    fn returns_the_message_and_leaves_it_readable() {
        set_last_error("boom");

        let (rc, message) = read_last_error(64);
        assert_eq!(rc, 4);
        assert_eq!(message, "boom");

        // Readable more than once: the managed side logs and rethrows off the same value.
        let (rc2, again) = read_last_error(64);
        assert_eq!(rc2, 4);
        assert_eq!(again, "boom");
    }

    #[test]
    fn truncates_on_a_char_boundary() {
        // Three 4-byte emoji. A buffer with room for 6 payload bytes must stop after the first
        // one rather than splitting the second, which would decode to U+FFFD managed-side.
        set_last_error("\u{1F44D}\u{1F44D}\u{1F44D}");

        let (rc, message) = read_last_error(7);

        assert_eq!(rc, 4, "should have emitted exactly one whole emoji");
        assert_eq!(message, "\u{1F44D}");
    }

    #[test]
    fn truncation_can_emit_nothing_rather_than_a_partial_char() {
        set_last_error("\u{1F44D}");
        // Room for 2 payload bytes, but the only char needs 4.
        let (rc, message) = read_last_error(3);
        assert_eq!(rc, 0);
        assert!(message.is_empty());
    }

    // The point of the whole channel: a failed spawn must say *why*.
    #[test]
    fn failed_spawn_names_the_command() {
            let _guard = crate::handle_test_lock();
        let bogus = "ntilde-no-such-shell-91b7fe";
        let c_cmd = CString::new(bogus).unwrap();
        let state = pty_spawn(
            c_cmd.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            80,
            24,
        );
        assert!(state.is_null(), "spawning {bogus} should fail");

        let (rc, message) = read_last_error(512);
        assert!(rc > 0, "expected a message, got rc={rc}");
        assert!(
            message.contains(bogus),
            "message should name the command; got: {message}"
        );
    }

    // The channel's contract: a -1 always describes *that* call. Without this, an invalid-argument
    // rejection returned -1 while leaving an older, unrelated message in place, so the caller was
    // told about the wrong failure - worse than being told nothing.
    #[test]
    fn invalid_read_arguments_replace_a_stale_message() {
        set_last_error("stale message from an unrelated earlier failure");

        let mut buf = [0u8; 16];
        assert_eq!(pty_read(std::ptr::null_mut(), buf.as_mut_ptr(), 16), -1);

        let (rc, message) = read_last_error(256);
        assert!(rc > 0);
        assert!(
            message.contains("pty_read called with invalid arguments"),
            "expected the read rejection, got: {message}"
        );
        assert!(!message.contains("stale"), "stale message survived: {message}");
    }

    #[test]
    fn invalid_write_arguments_replace_a_stale_message() {
        set_last_error("stale message from an unrelated earlier failure");

        let buf = [0u8; 16];
        assert_eq!(pty_write(std::ptr::null_mut(), buf.as_ptr(), 16), -1);

        let (rc, message) = read_last_error(256);
        assert!(rc > 0);
        assert!(
            message.contains("pty_write called with invalid arguments"),
            "expected the write rejection, got: {message}"
        );
        assert!(!message.contains("stale"), "stale message survived: {message}");
    }

    #[test]
    fn null_cmd_is_reported_rather_than_silently_null() {
            let _guard = crate::handle_test_lock();
        let state = pty_spawn(
            std::ptr::null(),
            std::ptr::null(),
            std::ptr::null(),
            80,
            24,
        );
        assert!(state.is_null());

        let (rc, message) = read_last_error(128);
        assert!(rc > 0);
        assert_eq!(message, "cmd was null");
    }

    // An empty command used to reach CreateProcessW, which resolved it to the first %PATH%
    // directory and reported "Access is denied" against a path nobody asked for. The spawn
    // must fail here instead, with a message that names the real problem.
    #[test]
    fn empty_cmd_is_rejected_before_the_os_sees_it() {
        let _guard = crate::handle_test_lock();
        for blank in ["", "   ", "\t"] {
            let c_cmd = CString::new(blank).unwrap();
            let state = pty_spawn(c_cmd.as_ptr(), std::ptr::null(), std::ptr::null(), 80, 24);
            assert!(state.is_null(), "spawning {blank:?} should fail");

            let (rc, message) = read_last_error(512);
            assert!(rc > 0, "expected a message for {blank:?}, got rc={rc}");
            assert!(
                message.contains("cmd was empty"),
                "message should name the empty command; got: {message}"
            );
            // The OS was never asked, so nothing it says can appear here. (The message
            // *mentions* the denial it prevents, hence matching on the API name and the
            // errno rather than on the phrase.)
            assert!(
                !message.contains("CreateProcessW") && !message.contains("os error 5"),
                "the OS should never have been asked; got: {message}"
            );
        }
    }

    #[test]
    fn a_real_command_is_not_rejected_as_empty() {
        assert_eq!(reject_unspawnable_command("cmd.exe"), None);
        assert_eq!(reject_unspawnable_command(" cmd.exe "), None);
    }

    #[test]
    fn a_successful_spawn_clears_a_previous_failure() {
            let _guard = crate::handle_test_lock();
        set_last_error("stale message from an earlier attempt");

        #[cfg(windows)]
        let (cmd, args) = ("cmd.exe", "/c exit");
        #[cfg(not(windows))]
        let (cmd, args) = ("/bin/sh", "-c 'exit 0'");

        let c_cmd = CString::new(cmd).unwrap();
        let c_args = CString::new(args).unwrap();
        let state = pty_spawn(
            c_cmd.as_ptr(),
            c_args.as_ptr(),
            std::ptr::null(),
            80,
            24,
        );
        assert!(!state.is_null(), "spawning {cmd} should succeed");

        let (rc, message) = read_last_error(128);
        assert_eq!(rc, 0, "stale message survived a successful spawn: {message}");

        pty_close(state);
    }
}

#[cfg(test)]
mod close_kills_child_tests {
    use super::*;
    use std::ffi::CString;
    use std::sync::atomic::{AtomicUsize, Ordering};

    // #120 item 2: portable_pty::Child follows std::process::Child - dropping it does not kill the
    // process. pty_close only closed handles and let the child drop, so any caller reaching
    // pty_close without first calling pty_cancel_read (notably RustPtySession.Dispose's
    // exception-unwind branch) orphaned the shell.
    //
    // Platform note, because it changes what this test proves. I mutation-checked it on Windows by
    // removing the new child.kill() from pty_close, and it still passed: on Windows dropping the
    // PtyState drops the ConPTY master, which closes the pseudoconsole, which ends the child as a
    // side effect. So on Windows the orphan does not reproduce and this test is only a guard.
    //
    // On Unix closing the master fd does *not* end a child that holds the slave, which is where the
    // orphan is real and where this test is load-bearing. It runs on Linux via the ubuntu leg of
    // the Rust FFI Tests job.
    #[test]
    fn close_without_cancel_terminates_the_child() {
            let _guard = crate::handle_test_lock();
        // A child that would outlive the test by a wide margin if it were not killed.
        #[cfg(windows)]
        let (cmd, args) = ("cmd.exe", "/c timeout /t 120 /nobreak >NUL");
        #[cfg(not(windows))]
        let (cmd, args) = ("/bin/sh", "-c 'sleep 120'");

        let c_cmd = CString::new(cmd).unwrap();
        let c_args = CString::new(args).unwrap();
        // force_portable: only the portable-pty path owns a `child`, and it is the one whose
        // teardown this test is about.
        let state = pty_spawn_impl(
            c_cmd.as_ptr(),
            c_args.as_ptr(),
            std::ptr::null(),
            80,
            24,
            &[],
            true,
        );
        assert!(!state.is_null(), "spawn failed");

        let pid = pty_get_pid(state);
        assert!(pid > 0, "expected a real pid, got {pid}");

        // Deliberately no pty_cancel_read: that is the path under test.
        pty_close(state);

        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(10)),
            "child pid {pid} survived pty_close - it has been orphaned"
        );
    }

    /// A shell that ended by itself has been waited for before anything tears its session down:
    /// pty_try_get_exit_code reported the exit, and that report is the wait. From then on the pid
    /// is free, and the system may have given it to another process. portable-pty's kill() signals
    /// the pid before it looks at the child, so neither teardown call may get that far - and this
    /// is the order the managed side runs them in every time a shell exits (the exit watcher, then
    /// Dispose).
    ///
    /// The session here has a child and no terminal, so nothing depends on a shell reading what is
    /// typed at it, on a read being cancelled, or on a console closing.
    #[test]
    fn a_child_already_waited_for_is_not_killed() {
        let _guard = crate::handle_test_lock();
        let kills = Arc::new(AtomicUsize::new(0));
        let state = session_without_a_terminal(Box::new(CountsKills {
            child: Box::new(spawn_exiting_with_3()),
            kills: kills.clone(),
        }));

        // The wait: as the exit watcher does it.
        let mut code: c_int = i32::MIN;
        let mut status = 0;
        for _ in 0..200 {
            // SAFETY: `state` is live until the pty_close below, and `code` is a local.
            status = unsafe { pty_try_get_exit_code(state, &mut code) };
            if status != 0 {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }

        pty_cancel_read(state);
        let after_cancel = kills.load(Ordering::SeqCst);
        pty_close(state);

        assert_eq!((status, code), (1, 3), "the child's exit was never reported");
        assert_eq!(after_cancel, 0, "pty_cancel_read killed a child that had been waited for");
        assert_eq!(
            kills.load(Ordering::SeqCst),
            0,
            "pty_close killed a child that had been waited for"
        );
    }

    /// A process that exits with status 3 at once, by itself.
    fn spawn_exiting_with_3() -> std::process::Child {
        // /d: without it cmd.exe first runs whatever the machine's AutoRun registry entry names
        // (Clink installs itself there), and the test would be at the mercy of that.
        #[cfg(windows)]
        let (cmd, args): (&str, &[&str]) = ("cmd.exe", &["/d", "/c", "exit 3"]);
        #[cfg(not(windows))]
        let (cmd, args): (&str, &[&str]) = ("/bin/sh", &["-c", "exit 3"]);

        std::process::Command::new(cmd)
            .args(args)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .expect("spawn a process that exits")
    }

    /// A session that is `child` and nothing else: no pseudoconsole, no master, nothing to read.
    /// Enough for the calls that look at the child, which is all they find to act on.
    fn session_without_a_terminal(child: Box<dyn portable_pty::Child + Send>) -> *mut PtyState {
        let state = PtyState {
            reader: Mutex::new(Box::new(std::io::empty())),
            writer: Mutex::new(Box::new(std::io::sink())),
            #[cfg(windows)]
            h_pc: Mutex::new(None),
            #[cfg(windows)]
            h_process: Mutex::new(None),
            master: Mutex::new(None),
            child: Mutex::new(Some(child)),
            #[cfg(windows)]
            read_thread_id: AtomicU32::new(0),
            #[cfg(unix)]
            cancel: CancelPipe::new().expect("the cancel pipe"),
            // No descriptor: a count of what it holds comes back as 0, and nothing reads it.
            #[cfg(unix)]
            master_fd: -1,
            #[cfg(unix)]
            carried: Mutex::new(Vec::new()),
        };
        Arc::into_raw(Arc::new(state)) as *mut PtyState
    }

    /// A child with every kill() counted and none passed on: by the time one arrives the pid may
    /// be another process's, and a test must not signal it either.
    #[derive(Debug)]
    struct CountsKills {
        child: Box<dyn portable_pty::Child + Send>,
        kills: Arc<AtomicUsize>,
    }

    impl portable_pty::ChildKiller for CountsKills {
        fn kill(&mut self) -> std::io::Result<()> {
            self.kills.fetch_add(1, Ordering::SeqCst);
            Ok(())
        }

        fn clone_killer(&self) -> Box<dyn portable_pty::ChildKiller + Send + Sync> {
            self.child.clone_killer()
        }
    }

    impl portable_pty::Child for CountsKills {
        fn try_wait(&mut self) -> std::io::Result<Option<portable_pty::ExitStatus>> {
            self.child.try_wait()
        }

        fn wait(&mut self) -> std::io::Result<portable_pty::ExitStatus> {
            self.child.wait()
        }

        fn process_id(&self) -> Option<u32> {
            self.child.process_id()
        }

        #[cfg(windows)]
        fn as_raw_handle(&self) -> Option<std::os::windows::io::RawHandle> {
            self.child.as_raw_handle()
        }
    }

    /// A child that ignores SIGHUP outlives portable-pty's grace period, and is then sent SIGKILL
    /// and not waited for. Nothing reaped it: it stayed a zombie for the life of the process that
    /// closed the session, and a zombie reads as a live process to anything that asks by pid.
    #[cfg(unix)]
    #[test]
    fn close_reaps_a_child_that_ignores_sighup() {
        let _guard = crate::handle_test_lock();
        let state = spawn_sh("-c \"trap '' HUP; echo ready; exec sleep 120\"");
        let pid = pty_get_pid(state);
        read_until(state, "ready"); // the trap is set

        pty_close(state);

        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(5)),
            "child pid {pid} is still in the process table after pty_close: killed, never reaped"
        );
    }

    /// The same through the normal teardown, pty_cancel_read and then pty_close.
    #[cfg(unix)]
    #[test]
    fn cancel_then_close_reaps_a_child_that_ignores_sighup() {
        let _guard = crate::handle_test_lock();
        let state = spawn_sh("-c \"trap '' HUP; echo ready; exec sleep 120\"");
        let pid = pty_get_pid(state);
        read_until(state, "ready");

        pty_cancel_read(state);
        pty_close(state);

        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(5)),
            "child pid {pid} is still in the process table after pty_close: killed, never reaped"
        );
    }

    /// A child that dies at the first signal can still be slow to leave: on macOS a process does not
    /// finish exiting while the terminal holds output nobody has read. It is still exiting when the
    /// grace period ends, and becomes a zombie only once the master is closed - after the last look
    /// anything took at it.
    #[cfg(unix)]
    #[test]
    fn close_reaps_a_child_whose_output_nobody_read() {
        let _guard = crate::handle_test_lock();
        let state = spawn_sh("-c \"echo unread; exec sleep 120\"");
        let pid = pty_get_pid(state);
        wait_for_unread_output(state);

        pty_close(state);

        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(5)),
            "child pid {pid} is still in the process table after pty_close: killed, never reaped"
        );
    }

    /// The same through the normal teardown: the cancel's kill and the close's kill each give up on
    /// the child while it is still exiting.
    #[cfg(unix)]
    #[test]
    fn cancel_then_close_reaps_a_child_whose_output_nobody_read() {
        let _guard = crate::handle_test_lock();
        let state = spawn_sh("-c \"echo unread; exec sleep 120\"");
        let pid = pty_get_pid(state);
        wait_for_unread_output(state);

        pty_cancel_read(state);
        pty_close(state);

        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(5)),
            "child pid {pid} is still in the process table after pty_close: killed, never reaped"
        );
    }

    /// A child that is not gone yet does not hold the close up, and is reaped when it does go.
    #[cfg(unix)]
    #[test]
    fn a_child_that_outlives_the_close_is_reaped_when_it_ends() {
        reaper::start().expect("the reaper thread");
        let (child, held) = spawn_held();
        let pid = child.id() as c_int;

        let stalled = release_if_stalled(&[&held]);
        reap(Box::new(child));
        let alive_after_the_reap = process_is_alive(pid);
        drop(stalled);

        held.release();
        assert!(
            alive_after_the_reap,
            "reap did not return until the child was gone: it is not meant to wait for it"
        );
        assert!(
            wait_for_process_exit(pid, std::time::Duration::from_secs(5)),
            "child pid {pid} ended after the close and was never reaped"
        );
    }

    /// The reaper looks at each child it holds and blocks on none, so a child that stays does not
    /// keep one that ended from being reaped.
    #[cfg(unix)]
    #[test]
    fn a_child_that_stays_does_not_keep_the_others_from_being_reaped() {
        reaper::start().expect("the reaper thread");
        let (staying, staying_held) = spawn_held();
        let staying_pid = staying.id() as c_int;
        let ending = [spawn_held(), spawn_held()];
        let ending_pids = ending.each_ref().map(|(child, _)| child.id() as c_int);
        let ending_held = ending.each_ref().map(|(_, held)| held.clone());

        let stalled = release_if_stalled(&[&staying_held, &ending_held[0], &ending_held[1]]);
        reap(Box::new(staying));
        for (child, _) in ending {
            reap(Box::new(child));
        }
        drop(stalled);
        for held in &ending_held {
            held.release();
        }
        let reaped = ending_pids.map(|pid| wait_for_process_exit(pid, std::time::Duration::from_secs(5)));
        let staying_was_alive = process_is_alive(staying_pid);

        staying_held.release();
        assert_eq!(reaped, [true, true], "a child that ended was not reaped while another stayed");
        assert!(staying_was_alive, "the child that was meant to stay ended");
        assert!(
            wait_for_process_exit(staying_pid, std::time::Duration::from_secs(5)),
            "child pid {staying_pid} ended last and was never reaped"
        );
    }

    /// What keeps a `spawn_held` child running: the write end of the pipe it reads.
    #[cfg(unix)]
    #[derive(Clone)]
    struct Held(Arc<Mutex<Option<std::process::ChildStdin>>>);

    #[cfg(unix)]
    impl Held {
        /// Ends the child, by closing the pipe. No signal, so nothing here can reach a pid that
        /// has been reaped and handed to another process.
        fn release(&self) {
            self.0.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).take();
        }
    }

    /// A child that runs until its `Held` is released: a `cat` with nothing to read.
    #[cfg(unix)]
    fn spawn_held() -> (std::process::Child, Held) {
        let mut child = std::process::Command::new("/bin/cat")
            .stdin(std::process::Stdio::piped())
            .stdout(std::process::Stdio::null())
            .spawn()
            .expect("spawn cat");
        let held = Held(Arc::new(Mutex::new(child.stdin.take())));
        (child, held)
    }

    /// Releases `children` after 5 s, unless what it returns is dropped first. For a `reap` that
    /// waits for its child after all: the test then fails in those 5 s, not never.
    #[cfg(unix)]
    fn release_if_stalled(children: &[&Held]) -> std::sync::mpsc::Sender<()> {
        let children: Vec<Held> = children.iter().map(|&held| held.clone()).collect();
        let (not_stalled, stalled) = std::sync::mpsc::channel::<()>();
        std::thread::spawn(move || {
            let timed_out = std::sync::mpsc::RecvTimeoutError::Timeout;
            if stalled.recv_timeout(std::time::Duration::from_secs(5)) == Err(timed_out) {
                for held in children {
                    held.release();
                }
            }
        });
        not_stalled
    }

    /// How long a test waits for its child to get ready. The child is closed before the test fails,
    /// so a child that never does costs this long and not its own 120 s.
    #[cfg(unix)]
    const READY_WAIT: std::time::Duration = std::time::Duration::from_secs(10);

    /// Returns once the child has written and become the `sleep` it execs.
    #[cfg(unix)]
    fn wait_for_unread_output(state: *mut PtyState) {
        let master = master_of(state);
        let deadline = std::time::Instant::now() + READY_WAIT;
        while bytes_waiting(master) == 0 {
            if std::time::Instant::now() >= deadline {
                pty_close(state);
                panic!("the child wrote nothing in {READY_WAIT:?}");
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        std::thread::sleep(std::time::Duration::from_millis(100));
    }

    /// The master descriptor of the session `state` points to. The pointer is checked here, where
    /// it is read through, and not only where it was made: `as_ref` gives `None` for a null one,
    /// and the test fails on that instead of reading through it.
    #[cfg(unix)]
    fn master_of(state: *mut PtyState) -> std::os::fd::RawFd {
        // SAFETY: null, which `as_ref` checks for, or a session this test spawned and has not yet
        // passed to pty_close, which is what keeps the `PtyState` alive.
        match unsafe { state.as_ref() } {
            Some(session) => session.master_fd,
            None => panic!("the session pointer is null"),
        }
    }

    #[cfg(unix)]
    fn spawn_sh(args: &str) -> *mut PtyState {
        let c_cmd = CString::new("/bin/sh").unwrap();
        // Double quotes in `args`: split_args keeps a double-quoted region as one argument.
        let c_args = CString::new(args).unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");
        state
    }

    /// Reads until the child has written `marker`. It reads only what the master already holds, so
    /// it never sits in a read the child may not answer.
    #[cfg(unix)]
    fn read_until(state: *mut PtyState, marker: &str) {
        let master = master_of(state);
        let deadline = std::time::Instant::now() + READY_WAIT;
        let mut seen = String::new();
        let mut buf = [0u8; 256];
        while !seen.contains(marker) {
            if std::time::Instant::now() >= deadline {
                pty_close(state);
                panic!("the child did not write {marker:?} in {READY_WAIT:?}: {seen:?}");
            }
            if bytes_waiting(master) == 0 {
                std::thread::sleep(std::time::Duration::from_millis(10));
                continue;
            }
            let rc = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
            if rc <= 0 {
                pty_close(state);
                panic!("the child ended before writing {marker:?}: {seen:?}");
            }
            seen.push_str(&String::from_utf8_lossy(&buf[..rc as usize]));
        }
    }

    /// True once the process is gone, polling until `timeout`.
    fn wait_for_process_exit(pid: c_int, timeout: std::time::Duration) -> bool {
        let deadline = std::time::Instant::now() + timeout;
        while std::time::Instant::now() < deadline {
            if !process_is_alive(pid) {
                return true;
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }
        !process_is_alive(pid)
    }

    #[cfg(windows)]
    fn process_is_alive(pid: c_int) -> bool {
        use windows_sys::Win32::Foundation::{CloseHandle, STILL_ACTIVE};
        use windows_sys::Win32::System::Threading::{
            GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
        };

        unsafe {
            let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid as u32);
            if handle == 0 {
                // Cannot open it at all: already reaped.
                return false;
            }
            let mut code: u32 = 0;
            let ok = GetExitCodeProcess(handle, &mut code);
            CloseHandle(handle);
            ok != 0 && code == STILL_ACTIVE as u32
        }
    }

    #[cfg(not(windows))]
    fn process_is_alive(pid: c_int) -> bool {
        // Signal 0 checks for existence without delivering anything. A zombie still counts as
        // alive here, as it does to anyone else who asks by pid: pty_close has to reap what it
        // kills, not only kill it.
        unsafe { libc::kill(pid, 0) == 0 }
    }
}

#[cfg(test)]
mod ffi_guard_tests {
    use super::*;

    #[test]
    fn ffi_guard_returns_default_on_panic() {
        let prev = std::panic::take_hook();
        std::panic::set_hook(Box::new(|_| {}));
        let rc = ffi_guard(-1, || -> c_int { panic!("boom") });
        std::panic::set_hook(prev);
        assert_eq!(rc, -1);
    }
}

#[cfg(test)]
mod passthrough_decision_tests {
    use super::*;

    // PSEUDOCONSOLE_PASSTHROUGH drops a child's direct stdout writes (e.g. pwsh 7's
    // VT prompt) when the host process has no real console. A GUI (WinExe) app never
    // has one, so it must take the portable-pty path; otherwise pwsh tabs render blank.
    #[test]
    fn uses_passthrough_only_when_a_real_console_exists_and_not_opted_out() {
        assert!(!should_skip_passthrough(false, true), "console host, no opt-out -> keep passthrough");
    }

    #[test]
    fn skips_passthrough_when_no_real_console() {
        assert!(should_skip_passthrough(false, false), "GUI app (no console) -> must skip passthrough");
    }

    #[test]
    fn env_opt_out_always_skips() {
        assert!(should_skip_passthrough(true, true));
        assert!(should_skip_passthrough(true, false));
    }
}

#[cfg(test)]
mod cancel_read_tests {
    use super::*;
    use std::ffi::CString;
    use std::time::Instant;

    // After pty_cancel_read, a blocked pty_read must return promptly so the read
    // thread can be joined (guards #119 / the Dispose join). The reader loops and
    // drains any ConPTY startup chatter (e.g. an ESC[6n DSR query); once the child
    // is idle the read blocks, and only a working cancel ends the loop. Without a
    // working cancel the loop blocks forever and join() never completes.
    #[test]
    fn cancel_read_unblocks_a_pending_read() {
            let _guard = crate::handle_test_lock();
        // A shell that just sleeps so it produces no output on its own.
        #[cfg(windows)]
        let (cmd, args) = ("cmd.exe", "/c timeout /t 30 /nobreak >NUL");
        #[cfg(not(windows))]
        let (cmd, args) = ("/bin/sh", "-c 'sleep 30'");

        let c_cmd = CString::new(cmd).unwrap();
        let c_args = CString::new(args).unwrap();
        let state = pty_spawn(
            c_cmd.as_ptr(),
            c_args.as_ptr(),
            std::ptr::null(),
            80,
            24,
        );
        assert!(!state.is_null(), "spawn failed");

        // Reader loop: keep reading (draining startup output) until a read returns
        // <= 0 (EOF, or aborted/errored by the cancel).
        let state_addr = state as usize;
        let reader = std::thread::spawn(move || {
            let ptr = state_addr as *mut PtyState;
            let mut buf = [0u8; 256];
            loop {
                let rc = pty_read(ptr, buf.as_mut_ptr(), buf.len() as c_int);
                if rc <= 0 {
                    return rc;
                }
            }
        });

        // Let startup output flush; the reader is now blocked on an idle child.
        std::thread::sleep(std::time::Duration::from_millis(1000));
        let start = Instant::now();
        pty_cancel_read(state);

        // The blocked read must return within a few seconds, not in ~30s.
        let rc = reader.join().expect("reader thread panicked");
        assert!(
            start.elapsed() < std::time::Duration::from_secs(5),
            "pty_read did not return promptly after cancel"
        );
        assert!(rc <= 0, "expected EOF(0) or error(-1) after cancel, got {rc}");

        // close must remain safe (idempotent vs the cancel that already ran).
        pty_close(state);
    }

    /// #548: a background job that ignores SIGHUP keeps the terminal open after the shell is
    /// killed, so the master never reports EOF. The cancel must end the read anyway, or the
    /// session's read thread (and everything it roots) waits until that job exits.
    #[cfg(unix)]
    #[test]
    fn cancel_read_returns_while_a_background_job_holds_the_terminal() {
        let _guard = crate::handle_test_lock();
        let c_cmd = CString::new("/bin/sh").unwrap();
        // Double quotes: split_args keeps a double-quoted region as one argument.
        let c_args =
            CString::new("-c \"(trap '' HUP; exec sleep 60) & echo job:$!; exec sleep 60\"").unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");

        // The job's pid, from its own line: the test ends it whatever happens.
        let mut seen = String::new();
        let mut buf = [0u8; 256];
        let job_pid: libc::pid_t = loop {
            let rc = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
            assert!(rc > 0, "the shell ended before naming its job: {seen:?}");
            seen.push_str(&String::from_utf8_lossy(&buf[..rc as usize]));
            if let Some(rest) = seen.split("job:").nth(1) {
                if let Some(line) = rest.split(['\r', '\n']).next().filter(|_| rest.contains('\n')) {
                    break line.trim().parse().expect("the job's pid");
                }
            }
        };

        let state_addr = state as usize;
        let (done_tx, done_rx) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let ptr = state_addr as *mut PtyState;
            let mut buf = [0u8; 256];
            loop {
                let rc = pty_read(ptr, buf.as_mut_ptr(), buf.len() as c_int);
                if rc <= 0 {
                    let _ = done_tx.send(rc);
                    return;
                }
            }
        });
        std::thread::sleep(std::time::Duration::from_millis(300)); // the reader is now waiting

        pty_cancel_read(state);
        let returned = done_rx.recv_timeout(std::time::Duration::from_secs(5));

        // End the job before asserting, so a failure leaves nothing running and the reader returns.
        unsafe { libc::kill(job_pid, libc::SIGKILL) };
        let rc = returned.expect("pty_read was still blocked 5 s after the cancel: the job holds the terminal");
        assert!(rc <= 0, "expected EOF(0) or error(-1) after cancel, got {rc}");
        pty_close(state);
    }

    /// The exit watcher cancels the read a moment after the shell exits, and the read loop may not
    /// have caught up by then (a slow output subscriber holds it). What the shell wrote last is still
    /// in the master: the cancel must not drop it (codex and coderabbit review of #577).
    #[cfg(unix)]
    #[test]
    fn a_cancel_lets_the_read_drain_what_the_master_already_holds() {
        let _guard = crate::handle_test_lock();
        let c_cmd = CString::new("/bin/sh").unwrap();
        let c_args = CString::new("-c \"i=0; while [ $i -lt 100 ]; do printf 0123456789; i=$((i+1)); done; echo END; exec sleep 60\"")
            .unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");

        // Nothing has been read: the shell's 1 KB and END are all waiting in the master.
        std::thread::sleep(std::time::Duration::from_millis(1000));
        pty_cancel_read(state);

        let mut seen = Vec::new();
        let mut buf = [0u8; 256];
        loop {
            let rc = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
            if rc <= 0 {
                break;
            }
            seen.extend_from_slice(&buf[..rc as usize]);
        }
        let text = String::from_utf8_lossy(&seen);
        assert!(text.contains("END"), "the cancel dropped what the master held: read {} bytes {text:?}", seen.len());
        pty_close(state);
    }

    /// What the cancel measures is what the master can read - the slave's output - and nothing of
    /// what was written to the master. macOS answers FIONREAD on a master with the second and 0 for
    /// the first, so a cancel there allowed no drain at all.
    #[cfg(unix)]
    #[test]
    fn bytes_waiting_counts_the_output_the_master_holds_and_not_its_input() {
        use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};
        let (mut master, mut slave) = (0 as c_int, 0 as c_int);
        let opened = unsafe {
            libc::openpty(&mut master, &mut slave, std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut())
        };
        assert_eq!(opened, 0, "openpty failed: {}", std::io::Error::last_os_error());
        let (master, slave) = unsafe { (OwnedFd::from_raw_fd(master), OwnedFd::from_raw_fd(slave)) };

        // Raw, so nothing is echoed back to the master and no newline is rewritten on the way out.
        let mut attrs: libc::termios = unsafe { std::mem::zeroed() };
        assert_eq!(unsafe { libc::tcgetattr(slave.as_raw_fd(), &mut attrs) }, 0);
        unsafe { libc::cfmakeraw(&mut attrs) };
        assert_eq!(unsafe { libc::tcsetattr(slave.as_raw_fd(), libc::TCSANOW, &attrs) }, 0);
        assert_eq!(bytes_waiting(master.as_raw_fd()), 0, "an idle master holds nothing");

        // The kernel may hand the bytes over a moment after the write returns: wait for the count.
        let waiting_becomes = |expected: usize| {
            let deadline = Instant::now() + std::time::Duration::from_secs(5);
            loop {
                let waiting = bytes_waiting(master.as_raw_fd());
                if waiting == expected || Instant::now() >= deadline {
                    return waiting;
                }
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
        };

        let output = b"last line";
        let written = unsafe { libc::write(slave.as_raw_fd(), output.as_ptr().cast(), output.len()) };
        assert_eq!(written, output.len() as isize);
        assert_eq!(waiting_becomes(output.len()), output.len(), "the slave's output is what the master holds");

        let input = b"typed";
        let written = unsafe { libc::write(master.as_raw_fd(), input.as_ptr().cast(), input.len()) };
        assert_eq!(written, input.len() as isize);
        // Checked only once the slave has that input to read, so a count of both directions cannot
        // pass by being asked too early (codex review of #1167).
        let deadline = Instant::now() + std::time::Duration::from_secs(5);
        let mut queued: c_int = 0;
        while queued != input.len() as c_int && Instant::now() < deadline {
            assert_eq!(unsafe { libc::ioctl(slave.as_raw_fd(), libc::FIONREAD, &mut queued) }, 0);
            if queued != input.len() as c_int {
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
        }
        assert_eq!(queued, input.len() as c_int, "the input never reached the slave");
        assert_eq!(bytes_waiting(master.as_raw_fd()), output.len(), "input written to the master is not counted");

        let mut buf = [0u8; 64];
        let read = unsafe { libc::read(master.as_raw_fd(), buf.as_mut_ptr().cast(), buf.len()) };
        assert_eq!(read, output.len() as isize);
        assert_eq!(waiting_becomes(0), 0, "read, it is no longer waiting");
    }

    /// The drain a cancel allows does not block (codex review of #1167). The count can promise more
    /// than a read gets - here five bytes more than the master holds - and past select's range
    /// nothing looks at the master before the read. The read takes what is there, and the next one
    /// ends at once, though the job that holds the terminal runs on.
    #[cfg(target_os = "macos")]
    #[test]
    fn a_cancelled_read_does_not_block_on_a_count_the_master_cannot_meet() {
        let _guard = crate::handle_test_lock();
        let c_cmd = CString::new("/bin/sh").unwrap();
        let c_args = CString::new("-c \"printf 'last line'; exec sleep 20\"").unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");
        let master = unsafe { (*state).master_fd };

        let output = b"last line";
        let deadline = Instant::now() + std::time::Duration::from_secs(10);
        while bytes_waiting(master) != output.len() && Instant::now() < deadline {
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        // The pipe's own cancel, not pty_cancel_read: that kills the job, and the slave must stay
        // open, or the read ends on EOF whether it blocks or not.
        unsafe { (*state).cancel.cancel(output.len() + 5) };

        // A range of 0 puts every descriptor past it, as in a process with over a thousand open.
        TEST_SELECT_RANGE.with(|range| range.set(Some(0)));
        let started = Instant::now();
        let mut buf = [0u8; 64];
        let first = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
        let mut rest = [0u8; 64];
        let second = pty_read(state, rest.as_mut_ptr(), rest.len() as c_int);
        let took = started.elapsed();
        TEST_SELECT_RANGE.with(|range| range.set(None));

        assert_eq!(first, output.len() as c_int, "what the master held is still read");
        assert_eq!(&buf[..output.len()], output);
        assert_eq!(second, 0, "the rest of the count is not there: the read ends");
        // Blocking, it would return only when the job exits, 20 s on.
        assert!(took < std::time::Duration::from_secs(10), "the cancelled read blocked for {took:?}");
        pty_close(state);
    }

    /// The case both reviews of #1167 named: the terminal's output is stopped, so the master holds
    /// what the cancel counted and no read can have it. Past select's range nothing screens that
    /// out before the read, which must end and not wait for the output to start again. It takes
    /// nothing, and leaves the master as it was: blocking, for the writer that shares its flags.
    #[cfg(target_os = "macos")]
    #[test]
    fn a_cancelled_read_does_not_wait_for_stopped_output_to_resume() {
        let _guard = crate::handle_test_lock();
        let c_cmd = CString::new("/bin/sh").unwrap();
        let c_args = CString::new("-c \"printf 'last line'; exec sleep 60\"").unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");
        let master = unsafe { (*state).master_fd };

        let slave_name = unsafe { libc::ptsname(master) };
        assert!(!slave_name.is_null(), "the slave has no name: {}", std::io::Error::last_os_error());
        let slave_path = unsafe { std::ffi::CStr::from_ptr(slave_name) }.to_owned();
        let flow = move |action: c_int| {
            let slave = unsafe { libc::open(slave_path.as_ptr(), libc::O_RDWR | libc::O_NOCTTY) };
            assert!(slave >= 0, "cannot open the slave: {}", std::io::Error::last_os_error());
            assert_eq!(unsafe { libc::tcflow(slave, action) }, 0);
            unsafe { libc::close(slave) };
        };
        flow(libc::TCOOFF);

        let output = "last line".len();
        let deadline = Instant::now() + std::time::Duration::from_secs(10);
        while bytes_waiting(master) != output && Instant::now() < deadline {
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        // The pipe's own cancel, not pty_cancel_read, which kills the job.
        unsafe { (*state).cancel.cancel(bytes_waiting(master)) };
        assert_eq!(unsafe { (*state).cancel.allowance() }, Some(output), "the cancel counted the stopped output");

        // A read that does block here would block for good: stopped output holds up the job's exit
        // too. So that the test fails and does not hang, the output starts again after a while, and
        // the blocked read then returns it. Starting it takes nothing from the master, so the
        // checks below stand whenever it happens.
        let (read_returned, wait) = std::sync::mpsc::channel::<()>();
        let rescue = std::thread::spawn(move || {
            if wait.recv_timeout(std::time::Duration::from_secs(5)).is_err() {
                flow(libc::TCOON);
            }
        });

        TEST_SELECT_RANGE.with(|range| range.set(Some(0)));
        let mut buf = [0u8; 64];
        let rc = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
        TEST_SELECT_RANGE.with(|range| range.set(None));
        let _ = read_returned.send(());
        rescue.join().expect("the rescue thread failed");

        assert_eq!(rc, 0, "stopped output cannot be read, and the read waited until it could be");
        assert_eq!(bytes_waiting(master), output, "and it took nothing");
        let flags = unsafe { libc::fcntl(master, libc::F_GETFL) };
        assert_eq!(flags & libc::O_NONBLOCK, 0, "the master was left non-blocking");
        pty_close(state);
    }

    /// The other side of draining (codex review of #577): a job that writes without pause keeps the
    /// master readable, so a cancel that waits for "nothing left to read" never comes. The read may
    /// drain what the master held when the cancel came, and no more.
    #[cfg(unix)]
    #[test]
    fn a_cancel_ends_the_read_while_a_job_keeps_writing() {
        let _guard = crate::handle_test_lock();
        let c_cmd = CString::new("/bin/sh").unwrap();
        let c_args = CString::new("-c \"(trap '' HUP; exec yes) & echo job:$!; exec sleep 60\"").unwrap();
        let state = pty_spawn(c_cmd.as_ptr(), c_args.as_ptr(), std::ptr::null(), 80, 24);
        assert!(!state.is_null(), "spawn failed");

        // The job's pid, from its own line among the job's `y`s: the test ends it whatever happens.
        let mut seen = String::new();
        let mut buf = [0u8; 4096];
        let job_pid: libc::pid_t = loop {
            let rc = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
            assert!(rc > 0, "the shell ended before naming its job");
            seen.push_str(&String::from_utf8_lossy(&buf[..rc as usize]));
            if let Some(rest) = seen.split("job:").nth(1) {
                let digits: String = rest.chars().take_while(char::is_ascii_digit).collect();
                if !digits.is_empty() && rest.len() > digits.len() {
                    break digits.parse().expect("the job's pid");
                }
            }
        };

        let state_addr = state as usize;
        let (done_tx, done_rx) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let ptr = state_addr as *mut PtyState;
            let mut buf = [0u8; 4096];
            loop {
                let rc = pty_read(ptr, buf.as_mut_ptr(), buf.len() as c_int);
                if rc <= 0 {
                    let _ = done_tx.send(rc);
                    return;
                }
                // A consumer slower than the job, as the app's parser and screen are: the master never
                // runs dry, so only a bounded drain lets the cancel end the read.
                std::thread::sleep(std::time::Duration::from_millis(2));
            }
        });
        std::thread::sleep(std::time::Duration::from_millis(300)); // reading the job's stream now

        pty_cancel_read(state);
        let returned = done_rx.recv_timeout(std::time::Duration::from_secs(5));

        unsafe { libc::kill(job_pid, libc::SIGKILL) };
        let rc = returned.expect("pty_read kept returning the job's output 5 s after the cancel");
        assert!(rc <= 0, "expected EOF(0) or error(-1) after cancel, got {rc}");
        pty_close(state);
    }

}

#[cfg(all(test, unix))]
mod top_up_tests {
    use super::*;
    use std::os::fd::{AsRawFd, FromRawFd};

    /// The size of a full read in these tests: small, so that a small buffer has room for several.
    const FULL_READ: usize = 8;

    /// A pipe stands in for the master: `top_up` only reads it, and changes its flags to do so.
    fn pipe() -> (std::fs::File, std::fs::File) {
        let mut fds = [0 as c_int; 2];
        assert_eq!(unsafe { libc::pipe(fds.as_mut_ptr()) }, 0);
        unsafe { (std::fs::File::from_raw_fd(fds[0]), std::fs::File::from_raw_fd(fds[1])) }
    }

    /// What the pipe still holds. Not `bytes_waiting`: on macOS that asks a tty for its output queue,
    /// which a pipe does not have.
    fn left_in_pipe(read_end: std::os::fd::RawFd) -> usize {
        let mut waiting: c_int = 0;
        assert_eq!(unsafe { libc::ioctl(read_end, libc::FIONREAD, &mut waiting) }, 0);
        waiting as usize
    }

    fn is_non_blocking(fd: std::os::fd::RawFd) -> bool {
        let flags = unsafe { libc::fcntl(fd, libc::F_GETFL) };
        assert!(flags >= 0);
        flags & libc::O_NONBLOCK != 0
    }

    /// `top_up` on a clock that moves a microsecond each time it is read, so that how many reads a
    /// test sees does not depend on how its thread is scheduled: nothing in these tests comes near
    /// the limit, and the gap passes after thirty looks at an empty master.
    fn top_up_on_a_test_clock(
        master: std::os::fd::RawFd,
        cancel: &CancelPipe,
        writer: &Mutex<()>,
        reader: &mut dyn Read,
        buf: &mut [u8],
        filled: usize,
        carried: &mut Vec<u8>,
    ) -> usize {
        let mut micros = 0;
        let mut clock = || {
            micros += 1;
            std::time::Duration::from_micros(micros)
        };
        top_up_with(master, cancel, writer, reader, buf, filled, carried, FULL_READ, &mut clock)
    }

    /// Hands out one scripted read at a time, then says there is nothing more for now.
    struct Reads(std::collections::VecDeque<&'static [u8]>);
    impl Read for Reads {
        fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
            let Some(next) = self.0.pop_front() else {
                return Err(std::io::ErrorKind::WouldBlock.into());
            };
            buf[..next.len()].copy_from_slice(next);
            Ok(next.len())
        }
    }

    /// What one call gathered: the chunk it returns, the read it set aside, and the reads it left.
    struct Gathered {
        chunk: Vec<u8>,
        carried: Vec<u8>,
        left: usize,
    }

    /// Tops up a read of `first` from the scripted `later` reads, into a buffer of `room` bytes.
    fn gather(first: &[u8], later: &[&'static [u8]], room: usize) -> Gathered {
        let _guard = handle_test_lock();
        let (read_end, _write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        let mut buf = vec![0u8; room];
        buf[..first.len()].copy_from_slice(first);
        let mut reads = Reads(later.iter().copied().collect());
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        let filled = top_up_on_a_test_clock(fd, &cancel, &writer, &mut reads, &mut buf, first.len(), &mut carried);
        assert!(!is_non_blocking(fd), "the master blocks again once the top-up is over");
        Gathered { chunk: buf[..filled].to_vec(), carried, left: reads.0.len() }
    }

    #[test]
    fn a_read_that_had_to_wait_for_its_output_is_not_part_of_a_burst() {
        // Output that was there when it was asked for took the call and no more; output a hundred
        // microseconds away, as from a program that writes now and then, took that long.
        assert!(is_a_burst(std::time::Duration::from_micros(2)));
        assert!(!is_a_burst(std::time::Duration::from_micros(100)));
        assert!(!is_a_burst(WAS_WAITING));
    }

    #[test]
    fn gathers_full_reads_until_one_comes_back_short() {
        let got = gather(b"11111111", &[b"22222222", b"333", b"44444444"], 256);
        assert_eq!(got.chunk, b"1111111122222222333");
        assert!(got.carried.is_empty());
        assert_eq!(got.left, 1, "the short read was the end of the burst: nothing was read after it");
    }

    #[test]
    fn a_short_read_goes_back_at_once() {
        // A line of a log, the echo of a keystroke: no wait for more and no look for it.
        let got = gather(b"line\r\n", &[b"22222222"], 256);
        assert_eq!(got.chunk, b"line\r\n");
        assert_eq!(got.left, 1, "the master was not read");
    }

    #[test]
    fn makes_no_read_into_less_room_than_a_full_read_may_need() {
        // Room for seven, and a full read is eight: taking seven would leave the eighth to arrive
        // with whatever came next, as one read that never was.
        let got = gather(b"11111111", &[b"22222222"], 2 * FULL_READ - 1);
        assert_eq!(got.chunk, b"11111111");
        assert_eq!(got.left, 1, "the read stays whole for the next one");
    }

    #[test]
    fn stops_once_another_full_read_might_not_fit() {
        // Room for two full reads after the first, by a byte; the third is left where it is.
        let got = gather(b"11111111", &[b"22222222", b"33333333", b"44444444"], 4 * FULL_READ - 1);
        assert_eq!(got.chunk, b"111111112222222233333333");
        assert_eq!(got.left, 1, "what might not fit was not read");
    }

    #[test]
    fn joins_reads_that_end_no_control_string() {
        // Text, a CSI sequence, the start of a string, an ESC that is not half of ST, and a backslash
        // that does not open a read.
        let got = gather(b"plain 12", &[b"\x1b[31mred", b"\x1b_Gt=f;A", b"\x1bMa\\bcde", b"tail"], 256);
        assert_eq!(got.chunk, b"plain 12\x1b[31mred\x1b_Gt=f;A\x1bMa\\bcdetail");
        assert!(got.carried.is_empty());
    }

    #[test]
    fn a_read_that_may_end_a_control_string_is_set_aside_whole() {
        // Whatever goes by chunks where a control string ends sees that read as the chunk it would
        // have been alone: not after the text gathered before it, and nothing gathered after it.
        for end in [&b"\x1b_Ga=q\x1b\\"[..], b"title\x07", b"c1 \x9c", b"utf-8 \xc2\x9c", b"half \x1b", b"\\ other half"] {
            let got = gather(b"plain 12", &[b"more 345", end, b"next"], 256);
            assert_eq!(got.chunk, b"plain 12more 345", "{end:?}");
            assert_eq!(got.carried, end, "{end:?}");
            assert_eq!(got.left, 1, "{end:?}: nothing was read after it");
        }
    }

    #[test]
    fn a_first_read_that_may_end_a_control_string_is_a_chunk_of_its_own() {
        for first in [&b"\x1b_Gq\x1b\\12"[..], b"title 1\x07", b"c1 c1 \x9c8", b"half 12\x1b", b"\\ other half"] {
            let got = gather(first, &[b"22222222"], 256);
            assert_eq!(got.chunk, first, "{first:?}");
            assert_eq!(got.left, 1, "{first:?}: the master was not read");
        }
    }

    #[test]
    fn pty_read_returns_a_read_that_was_set_aside_before_it_looks_at_the_master() {
        let _guard = handle_test_lock();
        // A shell that says nothing, so the master has nothing to read while this runs.
        let cmd = std::ffi::CString::new("/bin/sh").unwrap();
        let args = std::ffi::CString::new("-c 'sleep 30'").unwrap();
        let state = pty_spawn(cmd.as_ptr(), args.as_ptr(), std::ptr::null(), 80, 24);
        // The pointer is checked here, where it is read through: `as_ref` gives `None` for a null
        // one, and the test fails on that instead of reading through it.
        // SAFETY: null, which `as_ref` checks for, or the session spawned above, which is live
        // until the pty_close below.
        let Some(session) = (unsafe { state.as_ref() }) else {
            panic!("spawn failed");
        };
        session.carried.lock().unwrap().extend_from_slice(b"set aside");

        let mut buf = [0u8; 4];
        let mut got = Vec::new();
        for _ in 0..3 {
            let n = pty_read(state, buf.as_mut_ptr(), buf.len() as c_int);
            assert!(n > 0, "a read that was set aside is returned without a wait");
            got.extend_from_slice(&buf[..n as usize]);
        }
        assert_eq!(got, b"set aside", "in order, and in as many reads as the caller's buffer takes");
        assert!(session.carried.lock().unwrap().is_empty());

        pty_cancel_read(state);
        pty_close(state);
    }

    #[test]
    fn takes_what_is_waiting_and_returns_when_nothing_follows() {
        let _guard = handle_test_lock();
        let (mut read_end, mut write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        write_end.write_all(b"second 2").unwrap();

        let mut buf = [0u8; 64];
        buf[..8].copy_from_slice(b"first 11");
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        // The write end stays open, so a blocking read of the emptied pipe would not come back.
        let filled = top_up_on_a_test_clock(fd, &cancel, &writer, &mut read_end, &mut buf, 8, &mut carried);

        assert_eq!(&buf[..filled], b"first 11second 2");
        assert!(!is_non_blocking(fd), "the master blocks again once the top-up is over");
    }

    #[test]
    fn takes_nothing_more_once_the_read_is_cancelled() {
        let _guard = handle_test_lock();
        let (mut read_end, mut write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        write_end.write_all(b"late").unwrap();
        cancel.cancel(0);

        let mut buf = [0u8; 64];
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        let filled = top_up_on_a_test_clock(fd, &cancel, &writer, &mut read_end, &mut buf, 8, &mut carried);

        assert_eq!(filled, 8, "a cancelled read drains only its allowance, which pty_read counts");
        assert_eq!(left_in_pipe(fd), 4);
        assert!(carried.is_empty());
        assert!(!is_non_blocking(fd));
    }

    #[test]
    fn returns_what_it_holds_when_the_writer_is_gone() {
        let _guard = handle_test_lock();
        let (mut read_end, write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        drop(write_end);

        let mut buf = [0u8; 64];
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        assert_eq!(top_up_on_a_test_clock(fd, &cancel, &writer, &mut read_end, &mut buf, 8, &mut carried), 8);
        assert!(!is_non_blocking(fd));
    }

    #[test]
    fn leaves_the_flags_alone_while_a_write_is_in_flight() {
        let _guard = handle_test_lock();
        let (mut read_end, mut write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        write_end.write_all(b"more").unwrap();

        /// Fails the test if the master is non-blocking when it is read: a write in flight shares
        /// those flags and would fail where it should wait.
        struct ReadsOnlyWhileBlocking(std::fs::File);
        impl Read for ReadsOnlyWhileBlocking {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                assert!(!is_non_blocking(self.0.as_raw_fd()), "the flags changed under a write");
                self.0.read(buf)
            }
        }

        let mut buf = [0u8; 64];
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        let filled = {
            // What pty_write holds for the length of its write.
            let _write_in_flight = writer.lock().unwrap();
            let mut reader = ReadsOnlyWhileBlocking(read_end.try_clone().unwrap());
            top_up_on_a_test_clock(fd, &cancel, &writer, &mut reader, &mut buf, 8, &mut carried)
        };

        assert_eq!(filled, 8, "no top-up: the bytes in hand go back as they are");
        assert!(!is_non_blocking(fd));
        assert_eq!(left_in_pipe(fd), 4, "and what is waiting stays for the next read");

        // With the write over, the same call gathers it.
        let filled = top_up_on_a_test_clock(fd, &cancel, &writer, &mut read_end, &mut buf, 8, &mut carried);
        assert_eq!(&buf[8..filled], b"more");
    }

    #[test]
    fn a_write_cannot_begin_while_the_master_is_non_blocking() {
        let _guard = handle_test_lock();
        let (read_end, mut write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        write_end.write_all(b"more 123").unwrap();

        /// Stands in for the master's reader, and looks at the writer's lock on every read.
        struct SeesTheWriterLocked<'a>(std::fs::File, &'a Mutex<()>, usize);
        impl Read for SeesTheWriterLocked<'_> {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                assert!(is_non_blocking(self.0.as_raw_fd()), "a top-up read does not block");
                assert!(self.1.try_lock().is_err(), "no write can begin while the flags say non-blocking");
                self.2 += 1;
                self.0.read(buf)
            }
        }

        let mut buf = [0u8; 64];
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        let mut reader = SeesTheWriterLocked(read_end, &writer, 0);
        let filled = top_up_on_a_test_clock(fd, &cancel, &writer, &mut reader, &mut buf, 8, &mut carried);

        assert_eq!(&buf[8..filled], b"more 123");
        assert!(reader.2 >= 2, "it read what was there, and looked again before the gap had passed");
        assert!(writer.try_lock().is_ok(), "and the writer is free again afterwards");
        assert!(!is_non_blocking(fd));
    }

    #[test]
    fn the_clock_it_runs_on_is_the_one_that_ends_it() {
        // On the real clock: an empty master ends the top-up after the gap, not never.
        let _guard = handle_test_lock();
        let (mut read_end, _write_end) = pipe();
        let cancel = CancelPipe::new().unwrap();
        let writer = Mutex::new(());
        let mut buf = [0u8; 4096];
        let mut carried = Vec::new();
        let fd = read_end.as_raw_fd();
        assert_eq!(top_up(fd, &cancel, &writer, &mut read_end, &mut buf, MASTER_READ, &mut carried), MASTER_READ);
        assert!(!is_non_blocking(fd));
    }
}
