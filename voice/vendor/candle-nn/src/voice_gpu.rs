//! Optional inference-only path for immutable local-voice linear weights.
use candle::{DType, Device, Storage, Tensor, TensorId};
use libloading::os::windows::{Library, LOAD_LIBRARY_SEARCH_SYSTEM32};
use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::{c_void, CString},
    ptr,
};
#[path = "voice_plan.rs"]
mod voice_plan;
use voice_plan::{Matrix, Plan, Step};

type Handle = *mut c_void;
type Alloc = unsafe extern "system" fn(*mut u64, usize) -> i32;
type Upload = unsafe extern "system" fn(u64, *const c_void, usize) -> i32;
type Read = unsafe extern "system" fn(Handle, u64, usize) -> i32;
type Launch = unsafe extern "system" fn(
    Handle,
    u32,
    u32,
    u32,
    u32,
    u32,
    u32,
    u32,
    Handle,
    *mut Handle,
    *mut Handle,
) -> i32;
type Destroy = unsafe extern "system" fn(Handle) -> i32;
struct Ctx {
    handle: Handle,
    destroy: Destroy,
    _lib: Library,
}
impl Drop for Ctx {
    fn drop(&mut self) {
        unsafe {
            (self.destroy)(self.handle);
        }
    }
}
const COLS: usize = 8192;
const ROWS: usize = COLS * 3;
type AsyncUpload = unsafe extern "system" fn(u64, *const c_void, usize, Handle) -> i32;
type Release = unsafe extern "system" fn(Handle) -> i32;

// Each rendering thread owns one CUDA context and one work stream. There is
// only one in-flight batch. Pinned buffers are released before that context.
struct Transfer {
    stream: Handle,
    sync: Release,
    destroy: Release,
    free: Release,
    input: Handle,
    output: Handle,
    mapped: u64,
    upload: AsyncUpload,
}
impl Transfer {
    fn open(ctx: &Ctx) -> Option<Self> {
        unsafe {
            let l = &ctx._lib;
            let create: unsafe extern "system" fn(*mut Handle, u32) -> i32 =
                symbol(l, b"cuStreamCreate\0")?;
            let allocate: unsafe extern "system" fn(*mut Handle, usize, u32) -> i32 =
                symbol(l, b"cuMemHostAlloc\0")?;
            let mut t = Self {
                stream: ptr::null_mut(),
                sync: symbol(l, b"cuStreamSynchronize\0")?,
                destroy: symbol(l, b"cuStreamDestroy_v2\0")?,
                free: symbol(l, b"cuMemFreeHost\0")?,
                input: ptr::null_mut(),
                output: ptr::null_mut(),
                mapped: 0,
                upload: symbol(l, b"cuMemcpyHtoDAsync_v2\0")?,
            };
            // Blocking with respect to the default stream for one-off weight
            // uploads. Input + all sibling projections + output need one wait.
            let get: unsafe extern "system" fn(*mut u64, Handle, u32) -> i32 =
                symbol(l, b"cuMemHostGetDevicePointer_v2\0")?;
            // Publish each resource to its Drop guard only after success.
            // CU_MEMHOSTALLOC_DEVICEMAP (2) lets the kernel store its output
            // directly in pinned host memory without a second DMA transfer.
            let mut stream = ptr::null_mut();
            ok(create(&mut stream, 0))?;
            if stream.is_null() {
                return None;
            }
            t.stream = stream;
            let mut input = ptr::null_mut();
            ok(allocate(&mut input, COLS * 4, 0))?;
            if input.is_null() {
                return None;
            }
            t.input = input;
            let mut output = ptr::null_mut();
            ok(allocate(&mut output, ROWS * 4, 2))?;
            if output.is_null() {
                return None;
            }
            t.output = output;
            ptr::write_bytes(output.cast::<u8>(), 0, ROWS * 4);
            ok(get(&mut t.mapped, t.output, 0))?;
            if t.mapped == 0 {
                return None;
            }
            Some(t)
        }
    }
    fn send(&self, device: u64, values: &[f32]) -> Option<()> {
        if values.len() > COLS {
            return None;
        }
        unsafe {
            ptr::copy_nonoverlapping(values.as_ptr(), self.input.cast(), values.len());
            ok((self.upload)(
                device,
                self.input,
                values.len() * 4,
                self.stream,
            ))
        }
    }
    fn receive(&self, length: usize) -> Option<Vec<f32>> {
        if length > ROWS {
            return None;
        }
        unsafe {
            // No host read until all sibling kernels have completed.
            ok((self.sync)(self.stream))?;
            Some(std::slice::from_raw_parts(self.output.cast::<f32>(), length).to_vec())
        }
    }
}
impl Drop for Transfer {
    fn drop(&mut self) {
        unsafe {
            if !self.stream.is_null() {
                // On a driver error, let context destruction clean outstanding
                // allocations. Do not reuse memory still visible to a kernel.
                if (self.sync)(self.stream) != 0 {
                    return;
                }
                (self.destroy)(self.stream);
            }
            if !self.input.is_null() {
                (self.free)(self.input);
            }
            if !self.output.is_null() {
                (self.free)(self.output);
            }
        }
    }
}
struct Gpu {
    // Drop transfer and drain its stream before releasing the CUDA context.
    transfer: Option<Transfer>,
    spin: bool,
    plan: Option<Plan<TensorId>>,
    waits: u64,
    hits: u64,
    time: std::time::Duration,
    _ctx: Ctx,
    fun: Handle,
    alloc: Alloc,
    upload: Upload,
    read: Read,
    launch: Launch,
    input: u64,
    output: u64,
    weights: HashMap<TensorId, u64>,
    bytes: usize,
    calls: u64,
}
fn ok(status: i32) -> Option<()> {
    (status == 0).then_some(())
}
unsafe fn symbol<T: Copy>(l: &Library, name: &[u8]) -> Option<T> {
    Some(*unsafe { l.get::<T>(name) }.ok()?)
}
impl Gpu {
    fn init() -> Option<Self> {
        unsafe {
            if std::env::var("AWESOMEDIVE_VOICE_CUDA").as_deref() == Ok("0") {
                return None;
            }
            let l = Library::load_with_flags("nvcuda.dll", LOAD_LIBRARY_SEARCH_SYSTEM32).ok()?;
            let init: unsafe extern "system" fn(u32) -> i32 = symbol(&l, b"cuInit\0")?;
            let device: unsafe extern "system" fn(*mut i32, i32) -> i32 =
                symbol(&l, b"cuDeviceGet\0")?;
            let create: unsafe extern "system" fn(*mut Handle, u32, i32) -> i32 =
                symbol(&l, b"cuCtxCreate_v2\0")?;
            let destroy: Destroy = symbol(&l, b"cuCtxDestroy_v2\0")?;
            let load: unsafe extern "system" fn(*mut Handle, *const c_void) -> i32 =
                symbol(&l, b"cuModuleLoadData\0")?;
            let get: unsafe extern "system" fn(*mut Handle, Handle, *const i8) -> i32 =
                symbol(&l, b"cuModuleGetFunction\0")?;
            let alloc: Alloc = symbol(&l, b"cuMemAlloc_v2\0")?;
            let upload: Upload = symbol(&l, b"cuMemcpyHtoD_v2\0")?;
            let read: Read = symbol(&l, b"cuMemcpyDtoH_v2\0")?;
            let launch: Launch = symbol(&l, b"cuLaunchKernel\0")?;
            ok(init(0))?;
            let mut dev = 0;
            ok(device(&mut dev, 0))?;
            let mut handle = ptr::null_mut();
            // CU_CTX_MAP_HOST (8) is optional. Unsupported adapters keep
            // the synchronous CUDA transfer path. A failed CUDA context
            // falls through to AVX2 or standard CPU projection.
            // CU_CTX_SCHED_SPIN (1) applies only while a command is in flight.
            // No polling thread runs while the speech worker is idle.
            let mode = std::env::var("AWESOMEDIVE_VOICE_TRANSFER").unwrap_or_default();
            let spin = mode != "legacy" && mode != "mapped";
            let mapped = mode != "legacy" && create(&mut handle, 8 | u32::from(spin), dev) == 0;
            if !mapped {
                handle = ptr::null_mut();
                ok(create(&mut handle, 0, dev))?;
            }
            if handle.is_null() {
                return None;
            }
            let ctx = Ctx {
                handle,
                destroy,
                _lib: l,
            };
            // Keep at least 1 GiB of free VRAM for the desktop in addition
            // to the maximum 3300 MiB inference cache. Skip small adapters.
            let query: unsafe extern "system" fn(*mut usize, *mut usize) -> i32 =
                symbol(&ctx._lib, b"cuMemGetInfo_v2\0")?;
            let (mut free, mut total) = (0usize, 0usize);
            ok(query(&mut free, &mut total))?;
            if free < (3300 + 1024) * 1024 * 1024 {
                return None;
            }
            let ptx = CString::new(include_str!("voice.ptx")).ok()?;
            let mut module = ptr::null_mut();
            ok(load(&mut module, ptx.as_ptr().cast()))?;
            let mut fun = ptr::null_mut();
            ok(get(&mut fun, module, b"qwen_mv\0".as_ptr().cast()))?;
            let mut input = 0;
            let mut output = 0;
            ok(alloc(&mut input, COLS * 4))?;
            let transfer = if mapped { Transfer::open(&ctx) } else { None };
            if transfer.is_none() {
                ok(alloc(&mut output, ROWS * 4))?;
            }
            Some(Self {
                transfer,
                spin: spin && mapped,
                plan: (std::env::var("AWESOMEDIVE_VOICE_FUSE").as_deref() != Ok("0"))
                    .then(Plan::new),
                waits: 0,
                hits: 0,
                time: std::time::Duration::ZERO,
                _ctx: ctx,
                fun,
                alloc,
                upload,
                read,
                launch,
                input,
                output,
                weights: HashMap::new(),
                bytes: 0,
                calls: 0,
            })
        }
    }
    fn project(&mut self, x: &Tensor, w: &Tensor, n: usize, k: usize) -> Option<Tensor> {
        unsafe {
            let id = w.id();
            let fresh = !self.weights.contains_key(&id);
            let weights = if let Some(&p) = self.weights.get(&id) {
                p
            } else {
                let size = k * n * 2;
                if self.bytes + size > 3300 * 1024 * 1024 {
                    return None;
                }
                let (store, layout) = w.storage_and_layout();
                let Storage::Cpu(c) = &*store else {
                    return None;
                };
                let start = layout.start_offset();
                let vals = c.as_slice::<f32>().ok()?.get(start..start + k * n)?;
                // A converted preset model contains exact BF16 values, held as f32.
                if vals.iter().any(|v| v.to_bits() & 65535 != 0) {
                    return None;
                }
                let packed: Vec<u16> = vals.iter().map(|v| (v.to_bits() >> 16) as u16).collect();
                let mut p = 0;
                ok((self.alloc)(&mut p, size))?;
                ok((self.upload)(p, packed.as_ptr().cast(), size))?;
                self.bytes += size;
                self.weights.insert(id, p);
                p
            };
            let xv = x.flatten_all().ok()?.to_vec1::<f32>().ok()?;
            if xv.len() != k {
                return None;
            }
            let matrix = Matrix {
                id,
                addr: weights,
                rows: n,
                cols: k,
            };
            let mut shape = x.dims().to_vec();
            *shape.last_mut()? = n;
            let group = if let Some(plan) = self.plan.as_mut() {
                match plan.project(x.id(), &xv, matrix) {
                    Step::Run(group) => group,
                    Step::Ready(values) => {
                        self.hits += 1;
                        self.calls += 1;
                        return Tensor::from_vec(values, shape, &Device::Cpu).ok();
                    }
                }
            } else {
                vec![matrix]
            };
            let total: usize = group.iter().map(|p| p.rows).sum();
            if total > ROWS || group.is_empty() || group.len() > 3 {
                return None;
            }
            let (stream, output) = if let Some(t) = &self.transfer {
                t.send(self.input, &xv)?;
                (t.stream, t.mapped)
            } else {
                ok((self.upload)(self.input, xv.as_ptr().cast(), k * 4))?;
                (ptr::null_mut(), self.output)
            };
            // Up to three projections of x share a single launch. Matrices
            // remain in their original allocations. The PTX maps each warp
            // onto one row of the corresponding immutable matrix.
            let mut w0 = group[0].addr;
            let mut w1 = group.get(1).map(|p| p.addr).unwrap_or(0);
            let mut w2 = group.get(2).map(|p| p.addr).unwrap_or(0);
            let mut rows0 = group[0].rows as u32;
            let mut rows1 = rows0 + group.get(1).map(|p| p.rows as u32).unwrap_or(0);
            let mut result = output;
            let mut cols = k as u32;
            let mut argv: [Handle; 8] = [
                ptr::addr_of_mut!(w0).cast(),
                ptr::addr_of_mut!(self.input).cast(),
                ptr::addr_of_mut!(result).cast(),
                ptr::addr_of_mut!(cols).cast(),
                ptr::addr_of_mut!(w1).cast(),
                ptr::addr_of_mut!(w2).cast(),
                ptr::addr_of_mut!(rows0).cast(),
                ptr::addr_of_mut!(rows1).cast(),
            ];
            ok((self.launch)(
                self.fun,
                (total / 4) as u32,
                1,
                1,
                128,
                1,
                1,
                0,
                stream,
                argv.as_mut_ptr(),
                ptr::null_mut(),
            ))?;
            let mut y = if let Some(t) = &self.transfer {
                t.receive(total)?
            } else {
                let mut data = vec![0f32; total];
                ok((self.read)(
                    data.as_mut_ptr().cast(),
                    self.output,
                    total * 4,
                ))?;
                data
            };
            self.waits += 1;
            if !y.iter().all(|v| v.is_finite()) {
                return None;
            }
            if let Some(plan) = self.plan.as_mut() {
                plan.split(&group, &mut y)
            }
            if fresh {
                let (store, layout) = w.storage_and_layout();
                let Storage::Cpu(c) = &*store else {
                    return None;
                };
                let start = layout.start_offset();
                let vals = c.as_slice::<f32>().ok()?.get(start..start + k * n)?;
                for row in [0, n / 2, n - 1] {
                    let expected: f32 = xv
                        .iter()
                        .zip(&vals[row * k..(row + 1) * k])
                        .map(|(a, b)| a * b)
                        .sum();
                    if (expected - y[row]).abs() > 0.001 * (1. + expected.abs()) {
                        return None;
                    }
                }
            }
            self.calls += 1;
            Tensor::from_vec(y, shape, &Device::Cpu).ok()
        }
    }
}
thread_local!(static CUDA:RefCell<Option<Gpu>>=RefCell::new(Gpu::init()));
pub fn run(x: &Tensor, w: &Tensor) -> Option<Tensor> {
    let (n, k) = w.dims2().ok()?;
    if !x.device().is_cpu()
        || !w.device().is_cpu()
        || x.dtype() != DType::F32
        || w.dtype() != DType::F32
        || !w.is_contiguous()
        || x.elem_count() != k
        || x.dims().last() != Some(&k)
        || n % 4 != 0
        || k % 64 != 0
        || !(512..=8192).contains(&k)
        || !(256..=8192).contains(&n)
    {
        return None;
    }
    CUDA.with(|cell| {
        let mut state = cell.borrow_mut();
        let start = std::time::Instant::now();
        let v = state.as_mut()?.project(x, w, n, k);
        state.as_mut()?.time += start.elapsed();
        if v.is_none() {
            *state = None;
        }
        v
    })
}
pub fn stats() -> (usize, u64) {
    CUDA.with(|cell| {
        cell.borrow()
            .as_ref()
            .map(|gpu| (gpu.weights.len(), gpu.calls))
            .unwrap_or_default()
    })
}

pub fn telemetry() -> (&'static str, u64, u64, u128) {
    CUDA.with(|cell| {
        cell.borrow()
            .as_ref()
            .map(|gpu| {
                (
                    if gpu.transfer.is_some() {
                        if gpu.spin {
                            "spin"
                        } else {
                            "mapped"
                        }
                    } else {
                        "legacy"
                    },
                    gpu.hits,
                    gpu.waits,
                    gpu.time.as_millis(),
                )
            })
            .unwrap_or_default()
    })
}
