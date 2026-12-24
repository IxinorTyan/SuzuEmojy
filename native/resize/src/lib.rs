//! Both platforms resize the same encoded source, not OS-decoded bitmaps.
use gif::{ColorOutput, DecodeOptions, DisposalMethod, Encoder, Frame};
use image::{codecs::png::PngEncoder, ImageDecoder, ImageEncoder, ImageFormat, ImageReader};
use std::fs::File;
use std::io::{BufRead, BufReader, Seek};

type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

fn target(w: usize, h: usize, limit: usize) -> Result<(usize, usize)> {
    let side = w.max(h);
    if !(1..=720).contains(&limit) || side <= limit || w == 0 || h == 0 || w * h > 16_000_000 {
        return Err("invalid resize dimensions".into());
    }
    // Round to nearest, ties to even. Don't rely on the platform's float rounding.
    let fit = |n: usize| {
        let (q, r) = (n * limit / side, n * limit % side);
        (q + usize::from(2 * r > side || (2 * r == side && q % 2 == 1))).max(1)
    };
    Ok((fit(w), fit(h)))
}

// Exact pixel coverage in a common integer grid. Accumulate premultiplied
// colours and round just once when converting back to straight RGBA.
fn scale(src: &[u8], w: usize, h: usize, dw: usize, dh: usize) -> Vec<u8> {
    let mut out = Vec::with_capacity(dw * dh * 4);
    let area = (w * h) as u64;
    for y in 0..dh {
        let (top, bottom) = (y * h, (y + 1) * h);
        for x in 0..dw {
            let (left, right) = (x * w, (x + 1) * w);
            let mut a = 0u64;
            let mut rgb = [0u64; 3];
            for sy in top / dh..bottom.div_ceil(dh) {
                let dy = bottom.min((sy + 1) * dh) - top.max(sy * dh);
                for sx in left / dw..right.div_ceil(dw) {
                    let dx = right.min((sx + 1) * dw) - left.max(sx * dw);
                    let i = (sy * w + sx) * 4;
                    let weight = (dx * dy) as u64 * src[i + 3] as u64;
                    a += weight;
                    for c in 0..3 {
                        rgb[c] += src[i + c] as u64 * weight;
                    }
                }
            }
            let alpha = ((a + area / 2) / area) as u8;
            if alpha == 0 {
                out.extend_from_slice(&[0; 4]);
            } else {
                out.extend(rgb.map(|v| ((v + a / 2) / a) as u8));
                out.push(alpha);
            }
        }
    }
    out
}

fn png(rgba: &[u8], w: usize, h: usize) -> Result<Vec<u8>> {
    let mut out = Vec::new();
    PngEncoder::new(&mut out).write_image(
        rgba,
        w as u32,
        h as u32,
        image::ExtendedColorType::Rgba8,
    )?;
    Ok(out)
}

fn resize<R: BufRead + Seek>(
    input: R,
    limit: usize,
    animated: bool,
    cancelled: impl Fn() -> bool,
) -> Result<Vec<u8>> {
    let reader = ImageReader::new(input).with_guessed_format()?;
    if reader.format() == Some(ImageFormat::Gif) {
        return resize_gif(reader.into_inner(), limit, animated, cancelled);
    }
    if reader.format() == Some(ImageFormat::Jpeg) {
        // ARM NEON and x86 SIMD colour conversion can round differently.
        use zune_jpeg::zune_core::{colorspace::ColorSpace, options::DecoderOptions};
        let opts = DecoderOptions::default()
            .set_use_unsafe(false)
            .set_max_width(65535)
            .set_max_height(65535)
            .jpeg_set_out_colorspace(ColorSpace::RGBA);
        let mut jpeg = zune_jpeg::JpegDecoder::new_with_options(reader.into_inner(), opts);
        jpeg.decode_headers()?;
        let (w, h) = jpeg.dimensions().ok_or("missing JPEG dimensions")?;
        let (dw, dh) = target(w, h, limit)?;
        let rgba = jpeg.decode()?;
        if rgba.len() != w * h * 4 {
            return Err("unexpected JPEG layout".into());
        }
        return png(&scale(&rgba, w, h, dw, dh), dw, dh);
    }
    let decoder = reader.into_decoder()?;
    let (w, h) = decoder.dimensions();
    let (w, h) = (w as usize, h as usize);
    let (dw, dh) = target(w, h, limit)?;
    let src = image::DynamicImage::from_decoder(decoder)?.into_rgba8();
    png(&scale(&src, w, h, dw, dh), dw, dh)
}

fn resize_gif(
    input: impl BufRead,
    limit: usize,
    animated: bool,
    cancelled: impl Fn() -> bool,
) -> Result<Vec<u8>> {
    let mut options = DecodeOptions::new();
    options.set_color_output(ColorOutput::RGBA);
    options.check_frame_consistency(true);
    let mut decoder = options.read_info(input)?;
    let (w, h) = (decoder.width() as usize, decoder.height() as usize);
    let (dw, dh) = target(w, h, limit)?;
    let mut canvas = vec![0; w * h * 4];
    let mut encoder = Encoder::new(Vec::new(), dw as u16, dh as u16, &[])?;
    encoder.set_repeat(decoder.repeat())?;
    let mut pixels = 0;
    while let Some(frame) = decoder.read_next_frame()? {
        pixels += dw * dh;
        if cancelled() || pixels > 96 * 1024 * 1024 {
            return Err("cancelled or too many GIF pixels".into());
        }
        let previous = (frame.dispose == DisposalMethod::Previous).then(|| canvas.clone());
        let row = |y| ((frame.top as usize + y) * w + frame.left as usize) * 4;
        let stride = frame.width as usize * 4;
        for (y, line) in frame.buffer.chunks_exact(stride).enumerate() {
            let dst = &mut canvas[row(y)..row(y) + stride];
            for (to, from) in dst.chunks_exact_mut(4).zip(line.chunks_exact(4)) {
                if from[3] != 0 {
                    to.copy_from_slice(from);
                }
            }
        }
        let mut rgba = scale(&canvas, w, h, dw, dh);
        if !animated {
            return png(&rgba, dw, dh);
        }
        for pixel in rgba.chunks_exact_mut(4) {
            if pixel[3] < 128 {
                pixel.fill(0);
            }
        }
        let mut scaled = Frame::from_rgba_speed(dw as u16, dh as u16, &mut rgba, 10);
        scaled.delay = frame.delay;
        scaled.dispose = DisposalMethod::Background;
        encoder.write_frame(&scaled)?;
        if let Some(old) = previous {
            canvas = old;
        } else if frame.dispose == DisposalMethod::Background {
            for y in 0..frame.height as usize {
                canvas[row(y)..row(y) + stride].fill(0);
            }
        }
    }
    if pixels == 0 {
        return Err("empty GIF".into());
    }
    Ok(encoder.into_inner()?)
}

#[cfg(windows)]
#[no_mangle]
pub unsafe extern "C" fn suzu_resize_v1(
    path: *const u16,
    chars: i32,
    limit: i32,
    animated: i32,
    cancelled: extern "C" fn() -> i32,
    data: *mut *mut u8,
) -> i32 {
    use std::os::windows::ffi::OsStringExt;
    let name = std::ffi::OsString::from_wide(std::slice::from_raw_parts(path, chars as usize));
    let Ok(file) = File::open(name) else {
        return -1;
    };
    let Ok(Ok(bytes)) = std::panic::catch_unwind(|| {
        resize(BufReader::new(file), limit as usize, animated != 0, || {
            cancelled() != 0
        })
    }) else {
        return 0;
    };
    let length = bytes.len() as i32;
    *data = Box::into_raw(bytes.into_boxed_slice()) as *mut u8;
    length
}

#[cfg(windows)]
#[no_mangle]
pub unsafe extern "C" fn suzu_resize_free(data: *mut u8, length: i32) {
    drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(
        data,
        length as usize,
    )));
}

#[cfg(target_os = "android")]
#[no_mangle]
pub extern "system" fn Java_com_suzu_test_resource_clean_SharedResize_resize(
    mut env: jni::JNIEnv,
    _this: jni::objects::JObject,
    bytes: jni::objects::JByteArray,
    path: jni::objects::JString,
    limit: i32,
    animated: jni::sys::jboolean,
) -> jni::sys::jbyteArray {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| -> Result<Vec<u8>> {
        if path.is_null() {
            let data = env.convert_byte_array(bytes)?;
            resize(
                std::io::Cursor::new(data),
                limit as usize,
                animated != 0,
                || false,
            )
        } else {
            let name: String = env.get_string(&path)?.into();
            resize(
                BufReader::new(File::open(name)?),
                limit as usize,
                animated != 0,
                || false,
            )
        }
    }));
    match result {
        Ok(Ok(output)) => env
            .byte_array_from_slice(&output)
            .map(|a| a.into_raw())
            .unwrap_or_default(),
        _ => std::ptr::null_mut(),
    }
}
