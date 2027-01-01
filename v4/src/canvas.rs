//! Device-dependent resources live only while the corresponding HWND exists.
use std::cell::RefCell;
use windows::{
    Win32::{
        Foundation::{E_FAIL, GENERIC_WRITE, HWND},
        Graphics::{
            Direct2D::{Common::*, *},
            DirectWrite::*,
            Imaging::*,
        },
        System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance},
    },
    core::{HSTRING, Interface, Result, w},
};

pub type Rect = D2D_RECT_F;

pub fn rect(x: f32, y: f32, width: f32, height: f32) -> Rect {
    Rect {
        left: x,
        top: y,
        right: x + width,
        bottom: y + height,
    }
}

fn color(rgb: u32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: ((rgb >> 16) & 255) as f32 / 255.,
        g: ((rgb >> 8) & 255) as f32 / 255.,
        b: (rgb & 255) as f32 / 255.,
        a: 1.,
    }
}

type FontEntry = ((u16, bool, bool), IDWriteTextFormat);

pub struct Canvas {
    brush: ID2D1SolidColorBrush,
    target: ID2D1RenderTarget,
    fonts: RefCell<Vec<FontEntry>>,
    dw: IDWriteFactory,
}

impl Canvas {
    pub fn new(hwnd: HWND, width: u32, height: u32, dpi: f32) -> Result<Self> {
        unsafe {
            let factory: ID2D1Factory = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)?;
            let target = factory.CreateHwndRenderTarget(
                &D2D1_RENDER_TARGET_PROPERTIES {
                    r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                    dpiX: dpi,
                    dpiY: dpi,
                    ..Default::default()
                },
                &D2D1_HWND_RENDER_TARGET_PROPERTIES {
                    hwnd,
                    pixelSize: D2D_SIZE_U { width, height },
                    ..Default::default()
                },
            )?;
            Self::from_target(target.cast()?)
        }
    }
    fn from_target(target: ID2D1RenderTarget) -> Result<Self> {
        unsafe {
            target.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let dw = DWriteCreateFactory(DWRITE_FACTORY_TYPE_ISOLATED)?;
            let brush = target.CreateSolidColorBrush(&color(0), None)?;
            Ok(Self {
                brush,
                target,
                dw,
                fonts: RefCell::default(),
            })
        }
    }

    pub fn draw(&self, bg: u32, paint: impl FnOnce(&Self)) -> Result<()> {
        unsafe {
            self.target.BeginDraw();
            self.target.Clear(Some(&color(bg)));
            paint(self);
            self.target.EndDraw(None, None)
        }
    }

    pub fn fill(&self, area: Rect, radius: f32, rgb: u32) {
        unsafe {
            self.brush.SetColor(&color(rgb));
            self.target.FillRoundedRectangle(
                &D2D1_ROUNDED_RECT {
                    rect: area,
                    radiusX: radius,
                    radiusY: radius,
                },
                &self.brush,
            );
        }
    }

    pub fn border(&self, area: Rect, radius: f32, rgb: u32) {
        unsafe {
            self.brush.SetColor(&color(rgb));
            self.target.DrawRoundedRectangle(
                &D2D1_ROUNDED_RECT {
                    rect: area,
                    radiusX: radius,
                    radiusY: radius,
                },
                &self.brush,
                2.,
                None,
            );
        }
    }

    fn font(&self, size: u16, bold: bool, latin: bool) -> Result<IDWriteTextFormat> {
        let mut fonts = self.fonts.borrow_mut();
        if let Some((_, format)) = fonts.iter().find(|(key, _)| *key == (size, bold, latin)) {
            return Ok(format.clone());
        }
        unsafe {
            let weight = if bold {
                DWRITE_FONT_WEIGHT_SEMI_BOLD
            } else {
                DWRITE_FONT_WEIGHT_NORMAL
            };
            let format = self.dw.CreateTextFormat(
                if latin {
                    w!("Segoe UI")
                } else {
                    w!("Microsoft YaHei UI")
                },
                None,
                weight,
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                size as f32,
                w!("zh-CN"),
            )?;
            format.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
            format.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP)?;
            fonts.push(((size, bold, latin), format.clone()));
            Ok(format)
        }
    }

    pub fn width(&self, s: &str, size: u16, max: f32) -> f32 {
        let measured = || -> Result<f32> {
            let font = self.font(size, true, s.is_ascii())?;
            let mut metrics = DWRITE_TEXT_METRICS::default();
            unsafe {
                self.dw
                    .CreateTextLayout(&s.encode_utf16().collect::<Vec<_>>(), &font, max, 80.)?
                    .GetMetrics(&mut metrics)?;
            }
            Ok(metrics.width.min(max))
        };
        measured().unwrap_or(max)
    }

    pub fn text(
        &self,
        s: &str,
        area: Rect,
        size: u16,
        bold: bool,
        color_rgb: u32,
        align: DWRITE_TEXT_ALIGNMENT,
    ) {
        if let Ok(font) = self.font(size, bold, s.is_ascii()) {
            unsafe {
                let _ = font.SetTextAlignment(align);
                self.brush.SetColor(&color(color_rgb));
                self.target.DrawText(
                    &s.encode_utf16().collect::<Vec<_>>(),
                    &font,
                    &area,
                    &self.brush,
                    D2D1_DRAW_TEXT_OPTIONS_CLIP,
                    DWRITE_MEASURING_MODE_NATURAL,
                );
            }
        }
    }
}

pub fn save_png(
    path: &std::path::Path,
    width: u32,
    height: u32,
    dpi: f32,
    paint: impl FnOnce(&Canvas) -> Result<()>,
) -> Result<()> {
    unsafe {
        let wic: IWICImagingFactory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?;
        let bitmap = wic.CreateBitmap(
            width,
            height,
            &GUID_WICPixelFormat32bppBGR,
            WICBitmapCacheOnLoad,
        )?;
        let factory: ID2D1Factory = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)?;
        let target = factory.CreateWicBitmapRenderTarget(
            &bitmap,
            &D2D1_RENDER_TARGET_PROPERTIES {
                r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                dpiX: dpi,
                dpiY: dpi,
                ..Default::default()
            },
        )?;
        paint(&Canvas::from_target(target)?)?;
        let stream = wic.CreateStream()?;
        stream.InitializeFromFilename(&HSTRING::from(path.as_os_str()), GENERIC_WRITE.0)?;
        let enc = wic.CreateEncoder(&GUID_ContainerFormatPng, std::ptr::null())?;
        enc.Initialize(&stream, WICBitmapEncoderNoCache)?;
        let mut frame = None;
        enc.CreateNewFrame(&mut frame, std::ptr::null_mut())?;
        let frame = frame.ok_or_else(|| windows::core::Error::from_hresult(E_FAIL))?;
        frame.Initialize(None)?;
        frame.SetSize(width, height)?;
        let mut format = GUID_WICPixelFormat24bppBGR;
        frame.SetPixelFormat(&mut format)?;
        frame.WriteSource(&bitmap, std::ptr::null())?;
        frame.Commit()?;
        enc.Commit()
    }
}

impl Canvas {
    pub fn line(&self, x1: f32, y1: f32, x2: f32, y2: f32, width: f32, rgb: u32) {
        use windows_numerics::Vector2;
        unsafe {
            self.brush.SetColor(&color(rgb));
            let a = Vector2 { X: x1, Y: y1 };
            let b = Vector2 { X: x2, Y: y2 };
            self.target.DrawLine(a, b, &self.brush, width, None);
            let r = width * 0.5;
            for point in [a, b] {
                self.target.FillEllipse(
                    &D2D1_ELLIPSE {
                        point,
                        radiusX: r,
                        radiusY: r,
                    },
                    &self.brush,
                );
            }
        }
    }
    pub fn ring(&self, cx: f32, cy: f32, r: f32, width: f32, rgb: u32) {
        unsafe {
            self.brush.SetColor(&color(rgb));
            self.target.DrawEllipse(
                &D2D1_ELLIPSE {
                    point: windows_numerics::Vector2 { X: cx, Y: cy },
                    radiusX: r,
                    radiusY: r,
                },
                &self.brush,
                width,
                None,
            );
        }
    }
}
impl Canvas {
    pub fn set_dpi(&self, dpi: f32) {
        unsafe { self.target.SetDpi(dpi, dpi) }
    }
    pub fn resize(&self, width: u32, height: u32) -> windows::core::Result<()> {
        unsafe {
            self.target
                .cast::<ID2D1HwndRenderTarget>()?
                .Resize(&D2D_SIZE_U { width, height })
        }
    }
}
