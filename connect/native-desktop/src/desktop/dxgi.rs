//! A desktop session owns its device contexts, output duplicators and
//! host buffer on one thread. Never fall back to another source on loss.
use super::{Canvas, LIMIT_OUTPUTS, Rect, Rotation, Update, classify_update, layout};
use std::{
    mem::size_of_val,
    slice,
    time::{Duration, Instant},
};
use windows::Win32::{
    Foundation::{HANDLE, HMODULE, RECT},
    Graphics::{
        Direct3D::D3D_DRIVER_TYPE_UNKNOWN,
        Direct3D11::*,
        Dxgi::{Common::*, *},
    },
    System::{
        RemoteDesktop::{ProcessIdToSessionId, WTSGetActiveConsoleSessionId},
        StationsAndDesktops::{
            CloseDesktop, DESKTOP_READOBJECTS, GetUserObjectInformationW, OpenInputDesktop,
            UOI_NAME,
        },
        Threading::GetCurrentProcessId,
    },
    UI::WindowsAndMessaging::{
        GetSystemMetrics, SM_CMONITORS, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN, SM_XVIRTUALSCREEN,
        SM_YVIRTUALSCREEN,
    },
};
use windows::core::Interface;

type Capture<T> = Result<T, &'static str>;

// Matches the worker's Native.Interactive check. Reject disconnected
// sessions, remote/alternate desktops, secure prompts and lock screens.
fn console() -> Capture<()> {
    let mut session = 0;
    let mut name = [0u16; 64];
    // SAFETY: fixed-size caller-owned buffers. Close only the handle newly
    // opened here; no operation changes the caller's desktop.
    unsafe {
        ProcessIdToSessionId(GetCurrentProcessId(), &mut session).map_err(|_| "session")?;
        if session == 0 || session == u32::MAX || session != WTSGetActiveConsoleSessionId() {
            return Err("inactive console");
        }
        let input = OpenInputDesktop(Default::default(), false, DESKTOP_READOBJECTS)
            .map_err(|_| "inactive desktop")?;
        let ok = GetUserObjectInformationW(
            HANDLE(input.0),
            UOI_NAME,
            Some(name.as_mut_ptr().cast()),
            size_of_val(&name) as u32,
            None,
        );
        CloseDesktop(input).map_err(|_| "desktop close")?;
        ok.map_err(|_| "desktop identity")?;
    }
    if !super::default_desktop(&name) {
        return Err("non-default desktop");
    }
    Ok(())
}

fn area(rect: RECT) -> Capture<Rect> {
    Rect::new(rect.left, rect.top, rect.right, rect.bottom).ok_or("invalid rectangle")
}

fn devices(adapter: &IDXGIAdapter1) -> Capture<(ID3D11Device, ID3D11DeviceContext)> {
    let (mut device, mut context) = (None, None);
    // SAFETY: the device is created on the adapter that owns the output.
    // The driver type must be UNKNOWN when passing an explicit adapter.
    unsafe {
        D3D11CreateDevice(
            adapter,
            D3D_DRIVER_TYPE_UNKNOWN,
            HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut context),
        )
    }
    .map_err(|_| "D3D11 device")?;
    Ok((
        device.ok_or("D3D11 device")?,
        context.ok_or("D3D11 context")?,
    ))
}

struct Source {
    output: IDXGIOutput,
    original: DXGI_OUTPUT_DESC,
    bounds: Rect,
    rotation: Rotation,
    duplication: IDXGIOutputDuplication,
    context: ID3D11DeviceContext,
    staging: ID3D11Texture2D,
    ready: bool,
}

impl Source {
    fn open(
        output: IDXGIOutput,
        original: DXGI_OUTPUT_DESC,
        device: &ID3D11Device,
        context: &ID3D11DeviceContext,
    ) -> Capture<Self> {
        let bounds = area(original.DesktopCoordinates)?;
        let rotation = match original.Rotation {
            DXGI_MODE_ROTATION_IDENTITY | DXGI_MODE_ROTATION_UNSPECIFIED => Rotation::Identity,
            DXGI_MODE_ROTATION_ROTATE90 => Rotation::Clockwise,
            DXGI_MODE_ROTATION_ROTATE180 => Rotation::HalfTurn,
            DXGI_MODE_ROTATION_ROTATE270 => Rotation::CounterClockwise,
            _ => return Err("desktop rotation"),
        };
        let size = rotation.texture(bounds);
        let adapter_output = output
            .cast::<IDXGIOutput1>()
            .map_err(|_| "unsupported output")?;
        let mut stage = None;
        let desc = D3D11_TEXTURE2D_DESC {
            Width: size.width() as u32,
            Height: size.height() as u32,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            Usage: D3D11_USAGE_STAGING,
            CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
            ..Default::default()
        };
        // SAFETY: both interfaces are from the same adapter. No CPU reads
        // occur until the actual duplicated texture description is verified.
        let duplication = unsafe {
            let d = adapter_output
                .DuplicateOutput(device)
                .map_err(|_| "duplication unavailable")?;
            device
                .CreateTexture2D(&desc, None, Some(&mut stage))
                .map_err(|_| "desktop staging")?;
            d
        };
        Ok(Self {
            output,
            original,
            bounds,
            rotation,
            duplication,
            context: context.clone(),
            staging: stage.ok_or("desktop staging")?,
            ready: false,
        })
    }

    fn poll(&mut self, canvas: &mut Canvas, deadline: Instant) -> Capture<()> {
        loop {
            let wait = if self.ready {
                0
            } else {
                let remaining = deadline.saturating_duration_since(Instant::now());
                if remaining.is_zero() {
                    return Err("first frame timeout");
                }
                remaining.as_millis().clamp(1, 50) as u32
            };
            let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
            let mut resource = None;
            // SAFETY: worker-exclusive duplication, bounded wait, and valid
            // out-parameters. Release each acquired frame even on copy error.
            match unsafe {
                self.duplication
                    .AcquireNextFrame(wait, &mut info, &mut resource)
            } {
                Ok(()) => {}
                Err(e) if e.code() == DXGI_ERROR_WAIT_TIMEOUT => {
                    if self.ready {
                        return Ok(());
                    }
                    console()?;
                    continue;
                }
                Err(e) if e.code() == DXGI_ERROR_ACCESS_LOST => return Err("desktop lost"),
                Err(_) => return Err("desktop acquire"),
            }
            let update = classify_update(info.LastPresentTime, info.LastMouseUpdateTime);
            let result = if info.ProtectedContentMaskedOut.as_bool() {
                Err(super::PROTECTED_CONTENT)
            } else if update != Update::Pixels {
                // Pointer-only event. Never seed a fresh output from one.
                Ok(())
            } else {
                self.copy(canvas, resource.as_ref(), &info)
            };
            drop(resource);
            // SAFETY: exactly one successful acquisition on this path.
            unsafe { self.duplication.ReleaseFrame() }.map_err(|_| "desktop release")?;
            result?;
            if update == Update::Pixels {
                self.ready = true;
            }
            if self.ready {
                return Ok(());
            }
        }
    }

    // The current GPU texture already contains the move destinations.
    // Fetch those plus the dirty areas directly instead of replaying moves
    // from our CPU image. A complex, rotated or initial frame uses one copy.
    fn patches(&self, size: Rect, info: &DXGI_OUTDUPL_FRAME_INFO) -> Capture<Vec<Rect>> {
        const MAX: usize = 64;
        let bytes = info.TotalMetadataBufferSize as usize;
        if !self.ready
            || self.rotation != Rotation::Identity
            || bytes == 0
            || bytes > MAX * size_of::<RECT>()
        {
            return Ok(vec![size]);
        }
        let mut moves = [DXGI_OUTDUPL_MOVE_RECT::default(); MAX];
        let mut dirty = [RECT::default(); MAX];
        let (mut moved, mut changed) = (0u32, 0u32);
        // SAFETY: metadata is queried only while the frame is held. Buffer
        // sizes are in bytes and both output counts are validated below.
        unsafe {
            self.duplication
                .GetFrameMoveRects(size_of_val(&moves) as u32, moves.as_mut_ptr(), &mut moved)
                .map_err(|_| "desktop move metadata")?;
            self.duplication
                .GetFrameDirtyRects(size_of_val(&dirty) as u32, dirty.as_mut_ptr(), &mut changed)
                .map_err(|_| "desktop dirty metadata")?;
        }
        let (moved, changed) = (moved as usize, changed as usize);
        if moved > size_of_val(&moves)
            || changed > size_of_val(&dirty)
            || !moved.is_multiple_of(size_of::<DXGI_OUTDUPL_MOVE_RECT>())
            || !changed.is_multiple_of(size_of::<RECT>())
        {
            return Err("desktop metadata size");
        }
        let rects = moves[..moved / size_of::<DXGI_OUTDUPL_MOVE_RECT>()]
            .iter()
            .map(|m| m.DestinationRect)
            .chain(dirty[..changed / size_of::<RECT>()].iter().copied());
        let mut result = Vec::new();
        for r in rects {
            let patch = area(r)?;
            if !size.contains(patch) {
                return Err("desktop metadata bounds");
            }
            result.push(patch);
        }
        if result.is_empty() {
            result.push(size);
        }
        Ok(result)
    }

    fn copy(
        &self,
        canvas: &mut Canvas,
        resource: Option<&IDXGIResource>,
        info: &DXGI_OUTDUPL_FRAME_INFO,
    ) -> Capture<()> {
        let texture = resource
            .ok_or("missing texture")?
            .cast::<ID3D11Texture2D>()
            .map_err(|_| "texture type")?;
        let size = self.rotation.texture(self.bounds);
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        // SAFETY: valid texture retained until all copies complete.
        unsafe { texture.GetDesc(&mut desc) };
        if desc.Width as usize != size.width()
            || desc.Height as usize != size.height()
            || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM
            || desc.SampleDesc.Count != 1
            || desc.MipLevels != 1
            || desc.ArraySize != 1
        {
            return Err("desktop texture changed");
        }
        let patches = self.patches(size, info)?;
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        // SAFETY: matching formats, dimensions and sample counts. Patches
        // have already been validated against the source/destination.
        unsafe {
            for p in &patches {
                let src = D3D11_BOX {
                    left: p.left as u32,
                    top: p.top as u32,
                    right: p.right as u32,
                    bottom: p.bottom as u32,
                    front: 0,
                    back: 1,
                };
                self.context.CopySubresourceRegion(
                    &self.staging,
                    0,
                    src.left,
                    src.top,
                    0,
                    &texture,
                    0,
                    Some(&src),
                );
            }
            self.context
                .Map(&self.staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
                .map_err(|_| "desktop map")?;
        }
        let pitch = mapped.RowPitch as usize;
        let ptr = mapped.pData.cast::<u32>();
        let result = if ptr.is_null()
            || !ptr.is_aligned()
            || pitch < size.width() * 4
            || !pitch.is_multiple_of(4)
        {
            Err("desktop row pitch")
        } else {
            patches.iter().try_for_each(|&p| {
                canvas.blit(self.bounds, self.rotation, p, |y, x, w| {
                    // SAFETY: blit requests a single copied span wholly inside
                    // the mapped texture. No row padding is read, and the only
                    // lifetime of the borrow is within this synchronous call.
                    unsafe { slice::from_raw_parts(ptr.add(y * (pitch / 4) + x), w) }
                })
            })
        };
        // SAFETY: the successful Map has no outstanding CPU borrows.
        unsafe { self.context.Unmap(&self.staging, 0) };
        result
    }
}

pub(crate) struct Desktop {
    factory: IDXGIFactory1,
    sources: Vec<Source>,
    canvas: Canvas,
}

impl Desktop {
    pub(crate) fn open() -> Capture<Self> {
        console()?;
        // SAFETY: DXGI interfaces are held by owned COM references. Only
        // attached outputs from the same factory/device topology are used.
        let factory: IDXGIFactory1 = unsafe { CreateDXGIFactory1() }.map_err(|_| "DXGI factory")?;
        let mut sources = Vec::new();
        let mut rects = Vec::new();
        for index in 0u32.. {
            // SAFETY: factory stays alive during enumeration.
            let adapter = match unsafe { factory.EnumAdapters1(index) } {
                Ok(a) => a,
                Err(e) if e.code() == DXGI_ERROR_NOT_FOUND => break,
                Err(_) => return Err("adapter enumeration"),
            };
            let mut device = None;
            for n in 0u32.. {
                // SAFETY: active adapter retained above.
                let output = match unsafe { adapter.EnumOutputs(n) } {
                    Ok(o) => o,
                    Err(e) if e.code() == DXGI_ERROR_NOT_FOUND => break,
                    Err(_) => return Err("output enumeration"),
                };
                // SAFETY: the output reference remains live.
                let desc = unsafe { output.GetDesc() }.map_err(|_| "display description")?;
                if !desc.AttachedToDesktop.as_bool() {
                    continue;
                }
                rects.push(area(desc.DesktopCoordinates)?);
                layout(&rects).ok_or("desktop layout")?;
                if device.is_none() {
                    device = Some(devices(&adapter)?);
                }
                let (gpu, context) = device.as_ref().ok_or("missing device")?;
                sources.push(Source::open(output, desc, gpu, context)?);
            }
        }
        let canvas = Canvas::new(layout(&rects).ok_or("desktop layout")?)?;
        let desktop = Self {
            factory,
            sources,
            canvas,
        };
        desktop.validate()?;
        Ok(desktop)
    }

    pub(crate) fn bounds(&self) -> (i32, i32, u32, u32) {
        let r = self.canvas.bounds;
        (r.left, r.top, r.width() as u32, r.height() as u32)
    }

    fn validate(&self) -> Capture<()> {
        console()?;
        // SAFETY: scalar OS metrics and reads on live DXGI interfaces only.
        unsafe {
            let r = self.canvas.bounds;
            if self.sources.is_empty()
                || self.sources.len() > LIMIT_OUTPUTS
                || !self.factory.IsCurrent().as_bool()
                || GetSystemMetrics(SM_CMONITORS) as usize != self.sources.len()
                || GetSystemMetrics(SM_XVIRTUALSCREEN) != r.left
                || GetSystemMetrics(SM_YVIRTUALSCREEN) != r.top
                || GetSystemMetrics(SM_CXVIRTUALSCREEN) as usize != r.width()
                || GetSystemMetrics(SM_CYVIRTUALSCREEN) as usize != r.height()
            {
                return Err("desktop changed");
            }
            for s in &self.sources {
                if s.output.GetDesc().map_err(|_| "display lost")? != s.original {
                    return Err("display changed");
                }
            }
        }
        Ok(())
    }

    fn update(&mut self) -> Capture<()> {
        self.validate()?;
        self.canvas.begin(self.sources.iter().any(|s| !s.ready));
        let deadline = Instant::now() + Duration::from_millis(700);
        for source in &mut self.sources {
            source.poll(&mut self.canvas, deadline)?;
        }
        self.validate()
    }

    pub(crate) fn latest(&self) -> Capture<&[u32]> {
        self.validate()?;
        Ok(&self.canvas.pixels)
    }

    pub(crate) fn sample(&mut self) -> Capture<(&[u32], bool, &[u8])> {
        if let Err(e) = self.update() {
            self.sources.clear();
            self.canvas.clear();
            return Err(e);
        }
        Ok(self.canvas.sample())
    }
}
