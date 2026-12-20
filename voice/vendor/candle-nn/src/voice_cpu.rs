//! Dense, immutable F32 matrix times a single F32 row, only on supported CPUs.
//! All other shapes/devices use the standard Candle implementation.
use candle::{DType, Device, Storage, Tensor};
use rayon::prelude::*;
use std::arch::x86_64::*;

#[target_feature(enable = "avx2,fma")]
unsafe fn dot(x: &[f32], w: &[f32]) -> f32 {
    // Caller verifies both exact lengths, stride == 1 and k % 32 == 0.
    debug_assert_eq!(x.len(), w.len());
    debug_assert_eq!(x.len() % 32, 0);
    let mut sums = [_mm256_setzero_ps(); 4];
    for i in (0..x.len()).step_by(32) {
        for j in 0..4 {
            unsafe {
                let input = _mm256_loadu_ps(x.as_ptr().add(i + j * 8));
                let weights = _mm256_loadu_ps(w.as_ptr().add(i + j * 8));
                sums[j] = _mm256_fmadd_ps(input, weights, sums[j]);
            }
        }
    }
    let sum = _mm256_add_ps(
        _mm256_add_ps(sums[0], sums[1]),
        _mm256_add_ps(sums[2], sums[3]),
    );
    let half = _mm_add_ps(_mm256_castps256_ps128(sum), _mm256_extractf128_ps(sum, 1));
    let two = _mm_add_ps(half, _mm_movehl_ps(half, half));
    _mm_cvtss_f32(_mm_add_ss(two, _mm_shuffle_ps(two, two, 0x55)))
}

pub fn run(x: &Tensor, w: &Tensor) -> Option<Tensor> {
    if !(is_x86_feature_detected!("avx2") && is_x86_feature_detected!("fma")) {
        return None;
    }
    let (n, k) = w.dims2().ok()?;
    if !x.device().is_cpu()
        || !w.device().is_cpu()
        || x.dtype() != DType::F32
        || w.dtype() != DType::F32
        || !w.is_contiguous()
        || !x.is_contiguous()
        || x.elem_count() != k
        || x.dims().last() != Some(&k)
        || k % 32 != 0
        || !(512..=8192).contains(&k)
        || !(256..=8192).contains(&n)
    {
        return None;
    }
    let (xstore, xlayout) = x.storage_and_layout();
    let Storage::Cpu(xc) = &*xstore else {
        return None;
    };
    let (wstore, wlayout) = w.storage_and_layout();
    let Storage::Cpu(wc) = &*wstore else {
        return None;
    };
    let xs = xc
        .as_slice::<f32>()
        .ok()?
        .get(xlayout.start_offset()..xlayout.start_offset() + k)?;
    let ws = wc
        .as_slice::<f32>()
        .ok()?
        .get(wlayout.start_offset()..wlayout.start_offset() + k * n)?;
    let mut y = vec![0f32; n];
    y.par_chunks_mut(64)
        .zip(ws.par_chunks(k * 64))
        .for_each(|(outputs, block)| {
            for (out, row) in outputs.iter_mut().zip(block.chunks_exact(k)) {
                // SAFETY: runtime feature checks and checked x,w slices above.
                *out = unsafe { dot(xs, row) };
            }
        });
    let mut shape = x.dims().to_vec();
    *shape.last_mut()? = n;
    Tensor::from_vec(y, shape, &Device::Cpu).ok()
}
