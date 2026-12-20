//! The font library: registered fonts, and text measured, broken and positioned against them, as a stateless service. Layout runs in logical units at display scale 1 with unhinted, unquantized advances, so a measurement never depends on the scale the text is later drawn at; scale enters only when a glyph is rasterized.

use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use parley::fontique::{Blob, Collection, CollectionOptions, FamilyId, SourceCache};
use parley::{
    Alignment, AlignmentOptions, BaseDirection, FontContext, FontFamily, FontFamilyName,
    FontWeight, Layout, LayoutContext, PositionedLayoutItem, StyleProperty,
};
use skrifa::instance::{LocationRef, NormalizedCoord, Size};
use skrifa::outline::{DrawSettings, OutlinePen};
use skrifa::raw::TableProvider;
use skrifa::{FontRef, GlyphId, MetadataProvider};

use buckminster_core::ffi::{buckminster_enum, buckminster_struct};

/// The bundled default font, Inter (SIL Open Font License 1.1; its text is fonts/Inter-OFL.txt beside it).
pub const DEFAULT_FONT: &[u8] = include_bytes!("../fonts/Inter[opsz,wght].ttf");

// Shaped paragraphs kept for re-breaking. Each is one string's shaping (and an RTL paragraph is shaped twice: measured LTR, drawn RTL), so a large UI's live labels fit; past it the least recently used is reshaped on next use.
const SHAPED_CAPACITY: usize = 1024;

/// The largest size a glyph rasterizes at, in pixels per em: far past any UI text, and small enough that one mask can't exhaust memory.
pub const MAX_PIXELS_PER_EM: f32 = 2048.0;

/// How a paragraph is set: its size in logical units and its weight (1 to 1000; 400 is regular and 700 bold).
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct TextStyle {
    pub size: f32,
    pub weight: f32,
}

/// A paragraph broken at a width, in logical units: its widest line, total height, line count and first baseline.
#[buckminster_struct(audience = "game", extended, closed)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct TextMetrics {
    pub width: f32,
    pub height: f32,
    pub lines: u32,
    pub first_baseline: f32,
}

/// One positioned glyph: the face instance it draws from, its glyph id, and its origin on the baseline in logical units from the paragraph's top-left.
#[buckminster_struct(audience = "game", extended, closed)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct TextGlyph {
    pub instance: u32,
    pub glyph: u32,
    pub x: f32,
    pub y: f32,
}

/// A rasterized glyph's coverage mask: its size in pixels and its top-left's offset from the glyph origin, y down.
#[buckminster_struct(audience = "game", extended, closed)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TextRaster {
    pub width: u32,
    pub height: u32,
    pub left: i32,
    pub top: i32,
}

/// Where lines sit across the break width. Start and End follow the paragraph's direction.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TextAlign {
    Start = 0,
    Center = 1,
    End = 2,
}

/// Where a paragraph's lines go: the width they break and align within, the alignment, and the base direction. The editing queries take it as one argument: Mono's wasm interpreter calls a native function with at most 12 integer argument slots.
#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Placement {
    pub width: f32,
    pub align: TextAlign,
    pub rtl: bool,
}

// A face at one point in its design space, which is what a glyph id is drawn from: fallback mixes faces in one paragraph, and a variable font's weight is a coordinate.
struct Instance {
    data: Blob<u8>,
    index: u32,
    coords: Vec<NormalizedCoord>,
}

#[derive(Clone, PartialEq, Eq, Hash)]
struct InstanceKey {
    blob: u64,
    index: u32,
    coords: Vec<i16>,
}

#[derive(Clone, PartialEq, Eq, Hash)]
struct ShapeKey {
    text: String,
    families: Vec<u32>,
    size: u32,
    weight: u32,
    rtl: bool,
}

// One glyph run's face instance, whether it wanted synthetic bold, and its glyphs (id, x, y).
struct RunGlyphs {
    key: InstanceKey,
    instance: Instance,
    embolden: bool,
    glyphs: Vec<(u32, f32, f32)>,
}

struct Shaped {
    layout: Layout<()>,
    last_used: u64,
}

pub struct FontLibrary {
    fonts: FontContext,
    layouts: LayoutContext<()>,
    // A family's index here is its id across the FFI, so ids are this library's own and deterministic; 0 is the default font.
    families: Vec<FamilyId>,
    family_names: Vec<String>,
    instances: Vec<Instance>,
    instance_ids: HashMap<InstanceKey, u32>,
    shaped: HashMap<ShapeKey, Shaped>,
    clock: u64,
    // Instances already reported for drawing a missing glyph or wanting synthetic bold: each is said once per instance.
    reported_missing: HashSet<u32>,
    reported_embolden: HashSet<u32>,
}

impl FontLibrary {
    /// A library holding only the default font, as family 0.
    pub fn new() -> FontLibrary {
        let collection = Collection::new(CollectionOptions {
            shared: false,
            system_fonts: false,
        });
        let mut library = FontLibrary {
            fonts: FontContext {
                collection,
                source_cache: SourceCache::default(),
            },
            layouts: LayoutContext::new(),
            families: Vec::new(),
            family_names: Vec::new(),
            instances: Vec::new(),
            instance_ids: HashMap::new(),
            shaped: HashMap::new(),
            clock: 0,
            reported_missing: HashSet::new(),
            reported_embolden: HashSet::new(),
        };
        library
            .register(DEFAULT_FONT)
            .expect("the bundled default font registers");
        library
    }

    /// Registers a font file (TrueType or OpenType, one family) and returns its family. A file whose family is already registered (a bold face after the regular) joins that family and returns its id.
    pub fn register(&mut self, data: &[u8]) -> Result<u32, String> {
        if skrifa::raw::FileRef::new(data).is_err() {
            return Err(format!(
                "the {}-byte buffer is not a TrueType or OpenType font",
                data.len()
            ));
        }
        let registered = self
            .fonts
            .collection
            .register_fonts(Blob::new(Arc::new(data.to_vec())), None);
        let family = match registered.as_slice() {
            [] => {
                return Err(format!(
                    "the {}-byte font file holds no font the library can use",
                    data.len()
                ));
            }
            [(family, _)] => *family,
            _ => {
                return Err(format!(
                    "the font file holds {} families; register a file with one family",
                    registered.len()
                ));
            }
        };
        if let Some(existing) = self.families.iter().position(|known| *known == family) {
            self.shaped.clear();
            return Ok(existing as u32);
        }
        let name = self
            .fonts
            .collection
            .family_name(family)
            .ok_or("a registered family has no name")?
            .to_string();
        self.families.push(family);
        self.family_names.push(name);
        Ok((self.families.len() - 1) as u32)
    }

    /// The family registered under `name` (the font's own family name, matched exactly), if any.
    pub fn find(&self, name: &str) -> Option<u32> {
        self.family_names
            .iter()
            .position(|known| known == name)
            .map(|index| index as u32)
    }

    fn check_families(&self, families: &[u32]) -> Result<(), String> {
        for &family in families {
            if family as usize >= self.families.len() {
                return Err(format!(
                    "font family {family} is not one of this library's {} families",
                    self.families.len()
                ));
            }
        }
        Ok(())
    }

    fn check_style(style: &TextStyle) -> Result<(), String> {
        if !style.size.is_finite() || style.size <= 0.0 {
            return Err(format!(
                "text size must be finite and positive, not {}",
                style.size
            ));
        }
        if !style.weight.is_finite() || !(1.0..=1000.0).contains(&style.weight) {
            return Err(format!(
                "font weight must be between 1 and 1000, not {}",
                style.weight
            ));
        }
        Ok(())
    }

    // The paragraph shaped, from the cache or freshly; shaping is the expensive step, and a shaped layout re-breaks at any width.
    fn shaped(
        &mut self,
        text: &str,
        families: &[u32],
        style: &TextStyle,
        rtl: bool,
    ) -> Result<&mut Layout<()>, String> {
        self.check_families(families)?;
        Self::check_style(style)?;
        self.clock += 1;
        let key = ShapeKey {
            text: text.to_string(),
            families: families.to_vec(),
            size: style.size.to_bits(),
            weight: style.weight.to_bits(),
            rtl,
        };
        if !self.shaped.contains_key(&key) {
            if self.shaped.len() >= SHAPED_CAPACITY {
                let oldest = self
                    .shaped
                    .iter()
                    .min_by_key(|(_, shaped)| shaped.last_used)
                    .map(|(key, _)| key.clone())
                    .expect("a full cache has an entry");
                self.shaped.remove(&oldest);
            }
            // Fallback runs through the listed families, then the default.
            let mut names: Vec<FontFamilyName<'_>> = families
                .iter()
                .map(|&family| {
                    FontFamilyName::Named(self.family_names[family as usize].as_str().into())
                })
                .collect();
            names.push(FontFamilyName::Named(self.family_names[0].as_str().into()));
            let mut builder = self
                .layouts
                .ranged_builder(&mut self.fonts, text, 1.0, false);
            builder.set_base_direction(if rtl {
                BaseDirection::Rtl
            } else {
                BaseDirection::Ltr
            });
            builder.push_default(StyleProperty::FontFamily(FontFamily::List(names.into())));
            builder.push_default(StyleProperty::FontSize(style.size));
            builder.push_default(StyleProperty::FontWeight(FontWeight::new(style.weight)));
            let layout = builder.build(text);
            self.shaped.insert(
                key.clone(),
                Shaped {
                    layout,
                    last_used: 0,
                },
            );
        }
        let shaped = self.shaped.get_mut(&key).expect("inserted above");
        shaped.last_used = self.clock;
        Ok(&mut shaped.layout)
    }

    /// The paragraph broken at the placement's width and aligned within it: what `glyphs` draws and the editing queries measure, so a caret lands where the text drew.
    pub fn placed(
        &mut self,
        text: &str,
        families: &[u32],
        style: &TextStyle,
        placement: Placement,
    ) -> Result<&Layout<()>, String> {
        check_width(placement.width)?;
        let alignment = match placement.align {
            TextAlign::Start => Alignment::Start,
            TextAlign::Center => Alignment::Center,
            TextAlign::End => Alignment::End,
        };
        let layout = self.shaped(text, families, style, placement.rtl)?;
        layout.set_alignment(alignment, AlignmentOptions::default());
        layout.break_all_lines(Some(placement.width));
        Ok(layout)
    }

    /// The paragraph's min-content width (its widest unbreakable run) and max-content width (unwrapped).
    pub fn measure(
        &mut self,
        text: &str,
        families: &[u32],
        style: &TextStyle,
    ) -> Result<(f32, f32), String> {
        let widths = self
            .shaped(text, families, style, false)?
            .calculate_content_widths();
        Ok((widths.min, widths.max))
    }

    /// The paragraph broken at width.
    pub fn break_at(
        &mut self,
        text: &str,
        families: &[u32],
        style: &TextStyle,
        width: f32,
    ) -> Result<TextMetrics, String> {
        check_width(width)?;
        let layout = self.shaped(text, families, style, false)?;
        layout.break_all_lines(Some(width));
        Ok(TextMetrics {
            width: layout.width(),
            height: layout.height(),
            lines: layout.len() as u32,
            first_baseline: layout.first_baseline().unwrap_or(0.0),
        })
    }

    /// The paragraph broken at width and aligned within it, its glyphs in visual order written to out. Returns how many glyphs it has; when that exceeds out's length, nothing is written, and the caller retries with room.
    pub fn glyphs(
        &mut self,
        text: &str,
        families: &[u32],
        style: &TextStyle,
        placement: Placement,
        out: &mut [TextGlyph],
    ) -> Result<usize, String> {
        let layout = self.placed(text, families, style, placement)?;
        // Collected first: interning an instance needs the library mutably while the layout borrows it.
        let mut runs: Vec<RunGlyphs> = Vec::new();
        for line in layout.lines() {
            for item in line.items() {
                let PositionedLayoutItem::GlyphRun(glyph_run) = item else {
                    continue;
                };
                let run = glyph_run.run();
                let font = run.font();
                let coords: Vec<NormalizedCoord> = run
                    .normalized_coords()
                    .iter()
                    .map(|coord| NormalizedCoord::from_bits(coord.to_bits()))
                    .collect();
                let key = InstanceKey {
                    blob: font.data.id(),
                    index: font.index,
                    coords: coords.iter().map(|coord| coord.to_bits()).collect(),
                };
                let instance = Instance {
                    data: font.data.clone(),
                    index: font.index,
                    coords,
                };
                let glyphs = glyph_run
                    .positioned_glyphs()
                    .map(|glyph| (glyph.id, glyph.x, glyph.y))
                    .collect();
                runs.push(RunGlyphs {
                    key,
                    instance,
                    embolden: run.synthesis().embolden(),
                    glyphs,
                });
            }
        }
        let count: usize = runs.iter().map(|run| run.glyphs.len()).sum();
        if count > out.len() {
            return Ok(count);
        }
        let mut written = 0;
        for run in runs {
            let id = self.intern(run.key, run.instance);
            if run.embolden && self.reported_embolden.insert(id) {
                log::warn!(
                    "text: a font was asked for a weight it has no face or axis for, which would need synthetic bold; that isn't supported, so it draws at the nearest weight it has. Register the bold face."
                );
            }
            for (glyph, x, y) in run.glyphs {
                if glyph == 0 && self.reported_missing.insert(id) {
                    log::warn!(
                        "text: \"{}\" has characters no registered font covers, drawn as missing-glyph boxes; register a font that covers them.",
                        truncated(text)
                    );
                }
                out[written] = TextGlyph {
                    instance: id,
                    glyph,
                    x,
                    y,
                };
                written += 1;
            }
        }
        Ok(count)
    }

    fn intern(&mut self, key: InstanceKey, instance: Instance) -> u32 {
        if let Some(&id) = self.instance_ids.get(&key) {
            return id;
        }
        let id = self.instances.len() as u32;
        self.instances.push(instance);
        self.instance_ids.insert(key, id);
        id
    }

    /// Rasterizes a glyph of an instance at size_px pixels per em, its origin shifted right by subpixel quarter pixels (0-3), into out as one coverage byte per pixel, row-major. Returns the raster's size and placement; when it needs more than out's length, nothing is written, and the caller retries with room.
    pub fn rasterize(
        &self,
        instance: u32,
        glyph: u32,
        size_px: f32,
        subpixel: u32,
        out: &mut [u8],
    ) -> Result<TextRaster, String> {
        let face = self.instances.get(instance as usize).ok_or_else(|| {
            format!("glyph instance {instance} is not one this library handed out")
        })?;
        if !size_px.is_finite() || size_px <= 0.0 || size_px > MAX_PIXELS_PER_EM {
            return Err(format!(
                "a glyph's pixel size must be finite, positive and at most {MAX_PIXELS_PER_EM}, not {size_px}"
            ));
        }
        if subpixel > 3 {
            return Err(format!(
                "a subpixel offset is 0 to 3 quarter pixels, not {subpixel}"
            ));
        }
        let font = FontRef::from_index(face.data.data(), face.index)
            .map_err(|error| format!("font data unreadable: {error}"))?;
        let glyphs = font
            .maxp()
            .map_err(|error| format!("font data unreadable: {error}"))?
            .num_glyphs();
        if glyph >= u32::from(glyphs) {
            return Err(format!(
                "glyph {glyph} is not one of instance {instance}'s {glyphs} glyphs"
            ));
        }
        // A glyph with no outline (a bitmap-only glyph) draws nothing.
        let Some(outline) = font.outline_glyphs().get(GlyphId::new(glyph)) else {
            return Ok(TextRaster {
                width: 0,
                height: 0,
                left: 0,
                top: 0,
            });
        };
        let mut pen = ZenoPen {
            commands: Vec::new(),
            dx: subpixel as f32 / 4.0,
        };
        outline
            .draw(
                DrawSettings::unhinted(Size::new(size_px), LocationRef::new(&face.coords)),
                &mut pen,
            )
            .map_err(|error| format!("glyph {glyph} failed to draw: {error}"))?;
        if pen.commands.is_empty() {
            return Ok(TextRaster {
                width: 0,
                height: 0,
                left: 0,
                top: 0,
            });
        }
        let (mask, placement) = zeno::Mask::new(&pen.commands[..]).render();
        let raster = TextRaster {
            width: placement.width,
            height: placement.height,
            left: placement.left,
            top: placement.top,
        };
        if mask.len() <= out.len() {
            out[..mask.len()].copy_from_slice(&mask);
        }
        Ok(raster)
    }
}

impl Default for FontLibrary {
    fn default() -> FontLibrary {
        FontLibrary::new()
    }
}

fn check_width(width: f32) -> Result<(), String> {
    if !width.is_finite() || width < 0.0 {
        return Err(format!(
            "a break width must be finite and non-negative, not {width}"
        ));
    }
    Ok(())
}

// Enough of a paragraph to recognize it in a report.
fn truncated(text: &str) -> String {
    const SHOWN: usize = 40;
    match text.char_indices().nth(SHOWN) {
        Some((end, _)) => format!("{}…", &text[..end]),
        None => text.to_string(),
    }
}

// Font units are y up and masks y down, so y flips; the subpixel offset shifts x.
struct ZenoPen {
    commands: Vec<zeno::Command>,
    dx: f32,
}

impl OutlinePen for ZenoPen {
    fn move_to(&mut self, x: f32, y: f32) {
        self.commands
            .push(zeno::Command::MoveTo([x + self.dx, -y].into()));
    }

    fn line_to(&mut self, x: f32, y: f32) {
        self.commands
            .push(zeno::Command::LineTo([x + self.dx, -y].into()));
    }

    fn quad_to(&mut self, cx: f32, cy: f32, x: f32, y: f32) {
        self.commands.push(zeno::Command::QuadTo(
            [cx + self.dx, -cy].into(),
            [x + self.dx, -y].into(),
        ));
    }

    fn curve_to(&mut self, cx0: f32, cy0: f32, cx1: f32, cy1: f32, x: f32, y: f32) {
        self.commands.push(zeno::Command::CurveTo(
            [cx0 + self.dx, -cy0].into(),
            [cx1 + self.dx, -cy1].into(),
            [x + self.dx, -y].into(),
        ));
    }

    fn close(&mut self) {
        self.commands.push(zeno::Command::Close);
    }
}
