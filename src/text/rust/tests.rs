use super::library::{
    FontLibrary, Placement, TextAlign as Align, TextGlyph as PlacedGlyph, TextStyle as Style,
};

// A test font (SIL Open Font License; tests/fonts/NotoSansHebrew-OFL.txt), standing in for any font a game registers to cover a script the default lacks.
const HEBREW: &[u8] = include_bytes!("../tests/fonts/NotoSansHebrew[wdth,wght].ttf");

const BODY: Style = Style {
    size: 16.0,
    weight: 400.0,
};
const PARAGRAPH: &str = "The quick brown fox jumps over the lazy dog";

fn glyphs(
    library: &mut FontLibrary,
    text: &str,
    families: &[u32],
    width: f32,
    align: Align,
    rtl: bool,
) -> Vec<PlacedGlyph> {
    let empty = PlacedGlyph {
        instance: 0,
        glyph: 0,
        x: 0.0,
        y: 0.0,
    };
    let count = library
        .glyphs(
            text,
            families,
            &BODY,
            Placement { width, align, rtl },
            &mut [],
        )
        .expect("glyphs");
    let mut out = vec![empty; count];
    assert_eq!(
        library
            .glyphs(
                text,
                families,
                &BODY,
                Placement { width, align, rtl },
                &mut out
            )
            .expect("glyphs"),
        count
    );
    out
}

#[buckminster_test_support::test]
fn measure_minimum_is_the_widest_word_and_breaking_narrower_adds_lines() {
    let mut library = FontLibrary::new();
    let (min, max) = library.measure(PARAGRAPH, &[], &BODY).expect("measure");
    let (word, _) = library.measure("quick", &[], &BODY).expect("measure");
    assert!(min > 0.0 && min < max, "min {min}, max {max}");
    assert!(
        min >= word,
        "the minimum {min} fits the word 'quick' ({word})"
    );
    let one = library.break_at(PARAGRAPH, &[], &BODY, max).expect("break");
    let several = library.break_at(PARAGRAPH, &[], &BODY, min).expect("break");
    assert_eq!(one.lines, 1);
    assert!(several.lines > 1 && several.height > one.height);
    assert!(
        several.width <= min + 0.01,
        "no line is wider than the break width"
    );
}

#[buckminster_test_support::test]
fn measuring_is_unquantized() {
    // Advances are linear in the size, so doubling the size doubles the width exactly enough that no whole-pixel rounding hides in it.
    let mut library = FontLibrary::new();
    let (_, small) = library
        .measure(
            PARAGRAPH,
            &[],
            &Style {
                size: 10.0,
                weight: 400.0,
            },
        )
        .expect("measure");
    let (_, large) = library
        .measure(
            PARAGRAPH,
            &[],
            &Style {
                size: 20.0,
                weight: 400.0,
            },
        )
        .expect("measure");
    assert!(
        (large - 2.0 * small).abs() < 0.01,
        "10px {small}, 20px {large}"
    );
    assert_ne!(
        small.fract(),
        0.0,
        "an unquantized width is fractional for this paragraph"
    );
}

#[buckminster_test_support::test]
fn a_registered_family_covers_what_the_default_lacks_and_rtl_runs_right_to_left() {
    let mut library = FontLibrary::new();
    let hebrew = library.register(HEBREW).expect("register");
    assert_eq!(hebrew, 1);
    let placed = glyphs(&mut library, "שלום", &[hebrew], 1000.0, Align::Start, true);
    assert_eq!(placed.len(), 4);
    assert!(
        placed.iter().all(|glyph| glyph.glyph != 0),
        "every letter has a glyph"
    );
    // Glyphs come in visual order, left to right, so the first letter, shin, is the last and rightmost.
    assert!(
        placed.windows(2).all(|pair| pair[0].x < pair[1].x),
        "glyphs come in visual order"
    );
    let shin = glyphs(&mut library, "ש", &[hebrew], 1000.0, Align::Start, true)[0].glyph;
    assert_eq!(placed.last().expect("glyphs").glyph, shin);
    // Start-aligned right-to-left text hugs the right edge.
    assert!(placed.last().expect("glyphs").x > 900.0);
}

#[buckminster_test_support::test]
fn a_character_no_font_covers_is_reported_once() {
    let mut library = FontLibrary::new();
    log.expect(log::Level::Warn, |record| {
        record.message.contains("no registered font covers")
    });
    let placed = glyphs(&mut library, "abc שלום", &[], 1000.0, Align::Start, false);
    assert!(placed.iter().any(|glyph| glyph.glyph == 0));
    glyphs(&mut library, "שלום again", &[], 1000.0, Align::Start, false);
}

#[buckminster_test_support::test]
fn registering_what_isnt_a_font_is_refused() {
    let mut library = FontLibrary::new();
    let error = library
        .register(b"not a font at all")
        .expect_err("garbage registers");
    assert!(error.contains("not a TrueType or OpenType font"), "{error}");
    assert!(
        library.measure("x", &[1], &BODY).is_err(),
        "a family the library never handed out is refused"
    );
}

#[buckminster_test_support::test]
fn registering_a_family_again_returns_its_id() {
    let mut library = FontLibrary::new();
    let first = library.register(HEBREW).expect("register");
    assert_eq!(library.register(HEBREW).expect("register"), first);
}

#[buckminster_test_support::test]
fn a_glyph_rasterizes_at_its_pixel_size_and_subpixel_offset() {
    let mut library = FontLibrary::new();
    let placed = glyphs(&mut library, "H", &[], 100.0, Align::Start, false);
    let glyph = placed[0];
    let mut small = vec![0u8; 4096];
    let mut large = vec![0u8; 4096];
    let at16 = library
        .rasterize(glyph.instance, glyph.glyph, 16.0, 0, &mut small)
        .expect("rasterize");
    let at32 = library
        .rasterize(glyph.instance, glyph.glyph, 32.0, 0, &mut large)
        .expect("rasterize");
    assert!(at16.width > 0 && at16.height > 0);
    assert!(
        at32.height >= 2 * at16.height - 2 && at32.height <= 2 * at16.height + 2,
        "16px {at16:?}, 32px {at32:?}"
    );
    assert!(at16.top < 0, "the mask's top is above the baseline");
    let shifted = library
        .rasterize(glyph.instance, glyph.glyph, 16.0, 2, &mut large)
        .expect("rasterize");
    assert_ne!(
        &small[..(at16.width * at16.height) as usize],
        &large[..(shifted.width * shifted.height) as usize],
        "a half-pixel shift changes the coverage"
    );
    let mut tiny = [0u8; 4];
    let needs = library
        .rasterize(glyph.instance, glyph.glyph, 16.0, 0, &mut tiny)
        .expect("rasterize");
    assert_eq!(
        needs, at16,
        "a short buffer still reports the raster's size"
    );
    assert_eq!(tiny, [0; 4], "and nothing is written into it");
}

#[buckminster_test_support::test]
fn bad_arguments_are_refused() {
    let mut library = FontLibrary::new();
    assert!(
        library
            .measure(
                "x",
                &[],
                &Style {
                    size: 0.0,
                    weight: 400.0
                }
            )
            .is_err()
    );
    assert!(
        library
            .measure(
                "x",
                &[],
                &Style {
                    size: 16.0,
                    weight: f32::NAN
                }
            )
            .is_err()
    );
    assert!(library.break_at("x", &[], &BODY, f32::INFINITY).is_err());
    assert!(library.rasterize(99, 1, 16.0, 0, &mut []).is_err());
    let glyph = glyphs(&mut library, "H", &[], 100.0, Align::Start, false)[0];
    assert!(
        library
            .rasterize(glyph.instance, glyph.glyph, 16.0, 4, &mut [])
            .is_err()
    );
    assert!(
        library
            .rasterize(glyph.instance, 60_000, 16.0, 0, &mut [])
            .is_err(),
        "a glyph id the face doesn't have"
    );
    assert!(
        library
            .rasterize(glyph.instance, glyph.glyph, 4096.0, 0, &mut [])
            .is_err(),
        "a size past the limit, refused before any mask is made"
    );
}

mod editing {
    use super::super::editing::{
        TextAffinity, TextCaret, TextMotion, byte_index, caret_box, hit, moved, selection_boxes,
        utf16_index, word_at,
    };
    use super::super::library::{FontLibrary, Placement, TextAlign};
    use super::BODY;

    fn at(index: u32) -> TextCaret {
        TextCaret {
            index,
            affinity: TextAffinity::Downstream,
        }
    }

    fn placement(width: f32) -> Placement {
        Placement {
            width,
            align: TextAlign::Start,
            rtl: false,
        }
    }

    // Each motion from `from`, as a UTF-16 index, in `text` laid out at `width`.
    fn motion(text: &str, width: f32, from: u32, motion: TextMotion, preferred_x: f32) -> u32 {
        let mut library = FontLibrary::new();
        let layout = library
            .placed(text, &[], &BODY, placement(width))
            .expect("placed");
        moved(layout, text, at(from), motion, preferred_x)
            .expect("moved")
            .index
    }

    #[buckminster_test_support::test]
    fn utf16_indices_convert_through_surrogate_pairs() {
        let text = "a👍b";
        assert_eq!(byte_index(text, 1), Ok(1));
        assert_eq!(byte_index(text, 3), Ok(5));
        assert_eq!(byte_index(text, 4), Ok(6));
        assert!(byte_index(text, 2).is_err(), "inside the pair");
        assert!(byte_index(text, 5).is_err(), "past the end");
        assert_eq!(utf16_index(text, 5), 3);
    }

    #[buckminster_test_support::test]
    fn motions_move_by_cluster_word_and_line() {
        let text = "one two three";
        assert_eq!(motion(text, 1000.0, 0, TextMotion::Right, 0.0), 1);
        assert_eq!(motion(text, 1000.0, 0, TextMotion::WordRight, 0.0), 3);
        assert_eq!(motion(text, 1000.0, 5, TextMotion::LineEnd, 0.0), 13);
        assert_eq!(motion(text, 1000.0, 5, TextMotion::LineStart, 0.0), 0);
        assert_eq!(motion(text, 1000.0, 9, TextMotion::WordBackward, 0.0), 8);
        // Past the first line, Up goes to the start; past the last, Down to the end.
        assert_eq!(motion(text, 1000.0, 5, TextMotion::Up, 30.0), 0);
        assert_eq!(motion(text, 1000.0, 5, TextMotion::Down, 30.0), 13);
    }

    #[buckminster_test_support::test]
    fn up_and_down_aim_at_the_preferred_x() {
        // Narrow enough that each word is its own line.
        let text = "aaaa bb aaaa";
        let mut library = FontLibrary::new();
        let layout = library
            .placed(text, &[], &BODY, placement(40.0))
            .expect("placed");
        let end_of_first = caret_box(layout, text, at(4)).expect("caret").x;
        // From the end of the first line down through the short one, aiming where the caret began: the third line's end, not the short line's.
        let short = moved(layout, text, at(4), TextMotion::Down, end_of_first).expect("down");
        assert_eq!(
            (short.index, short.affinity),
            (8, TextAffinity::Upstream),
            "the short line's end, after its space, is as near as it gets"
        );
        let third = moved(layout, text, short, TextMotion::Down, end_of_first).expect("down");
        assert_eq!(third.index, 12);
    }

    #[buckminster_test_support::test]
    fn backspace_takes_one_character_but_a_whole_emoji() {
        // e + combining acute is one cluster; Backspace takes the accent alone.
        assert_eq!(
            motion("e\u{301}", 1000.0, 2, TextMotion::DeleteBackward, 0.0),
            1
        );
        // A thumbs-up with a skin tone is one cluster of four UTF-16 units, which goes whole.
        assert_eq!(motion("👍🏽", 1000.0, 4, TextMotion::DeleteBackward, 0.0), 0);
        assert_eq!(
            motion("e\u{301}x", 1000.0, 0, TextMotion::DeleteForward, 0.0),
            2,
            "Delete takes the whole next cluster"
        );
    }

    #[buckminster_test_support::test]
    fn a_point_hits_the_nearest_caret_and_a_caret_draws_where_it_hits() {
        let text = "hello";
        let mut library = FontLibrary::new();
        let layout = library
            .placed(text, &[], &BODY, placement(1000.0))
            .expect("placed");
        let third = caret_box(layout, text, at(3)).expect("caret");
        assert_eq!(third.width, 0.0);
        assert!(third.height > 0.0);
        assert_eq!(hit(layout, text, third.x + 0.5, third.y + 1.0).index, 3);
        assert_eq!(hit(layout, text, -10.0, 1.0).index, 0);
        assert_eq!(hit(layout, text, 999.0, 1.0).index, 5);
    }

    #[buckminster_test_support::test]
    fn a_selection_across_lines_draws_a_box_per_line_and_a_word_is_found_under_a_point() {
        let text = "aaaa bbbb";
        let mut library = FontLibrary::new();
        let layout = library
            .placed(text, &[], &BODY, placement(40.0))
            .expect("placed");
        assert_eq!(selection_boxes(layout, text, 2, 7).expect("boxes").len(), 2);
        let second_line = caret_box(layout, text, at(6)).expect("caret");
        let word = word_at(layout, text, second_line.x, second_line.y + 1.0);
        assert_eq!((word.start, word.end), (5, 9));
    }

    #[buckminster_test_support::test]
    fn grapheme_lengths_count_a_cluster_whole() {
        assert_eq!(crate::editing::grapheme_lengths(""), Vec::<usize>::new());
        // An accented letter built from two code points, then a flag of two regional indicators.
        assert_eq!(
            crate::editing::grapheme_lengths("ae\u{301}🇫🇷"),
            vec![1, 3, 8]
        );
    }
}
