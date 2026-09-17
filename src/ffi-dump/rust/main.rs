//! buckminster-ffi-dump: links every buckminster_*-exporting crate with its ffi-dump feature on, collects the inventory metadata that #[buckminster_export]/#[buckminster_struct]/#[buckminster_enum] registered, and writes it as sorted, deterministic JSON for the C# emitter (tools/lib/ffigen.py).

use serde::Serialize;

use buckminster_core::ffi::meta::{MetaEnum, MetaExport, MetaObject, MetaStruct, MetaTrait};
// Inventory submissions only exist in crates the binary actually links; an unreferenced dependency is dropped and its exports silently vanish from the dump.
use buckminster_host_desktop as _;
use buckminster_input as _;
use buckminster_rll as _;
use buckminster_windowing as _;

#[derive(Serialize)]
struct Dump {
    exports: Vec<&'static MetaExport>,
    structs: Vec<&'static MetaStruct>,
    enums: Vec<&'static MetaEnum>,
    traits: Vec<&'static MetaTrait>,
    objects: Vec<&'static MetaObject>,
}

/// The full dump, sorted by (crate, name) at every level -- inventory iteration order is link-dependent, and the emitter's write-if-changed discipline needs byte-stable output.
fn dump_json() -> String {
    let mut exports: Vec<&'static MetaExport> =
        buckminster_core::ffi::inventory::iter::<MetaExport>().collect();
    exports.sort_by_key(|export| (export.crate_name, export.name));
    let mut structs: Vec<&'static MetaStruct> =
        buckminster_core::ffi::inventory::iter::<MetaStruct>().collect();
    structs.sort_by_key(|item| (item.crate_name, item.name));
    let mut enums: Vec<&'static MetaEnum> =
        buckminster_core::ffi::inventory::iter::<MetaEnum>().collect();
    enums.sort_by_key(|item| (item.crate_name, item.name));
    let mut traits: Vec<&'static MetaTrait> =
        buckminster_core::ffi::inventory::iter::<MetaTrait>().collect();
    traits.sort_by_key(|item| (item.crate_name, item.name));
    let mut objects: Vec<&'static MetaObject> =
        buckminster_core::ffi::inventory::iter::<MetaObject>().collect();
    objects.sort_by_key(|item| (item.crate_name, item.name));
    validate_event_ids(&structs);
    let dump = Dump {
        exports,
        structs,
        enums,
        traits,
        objects,
    };
    let mut json =
        serde_json::to_string_pretty(&dump).expect("the meta types serialize infallibly");
    json.push('\n');
    json
}

/// Event-type-id collision fence: the hash is the type's identity on the wire and this binary is the one place that sees every registered event type, so a collision dies here -- at codegen time -- rather than as cross-routed events at runtime.
fn validate_event_ids(structs: &[&'static MetaStruct]) {
    let mut ids: std::collections::HashMap<u64, (&str, &str)> = std::collections::HashMap::new();
    for item in structs {
        if let Some(type_id) = item.type_id
            && let Some((crate_name, name)) = ids.insert(type_id, (item.crate_name, item.name))
        {
            panic!(
                "event type id collision: {crate_name}::{name} and {}::{} both hash to {type_id:#018x}; rename one",
                item.crate_name, item.name
            );
        }
    }
}

fn main() {
    let mut args = std::env::args().skip(1);
    let (Some(path), None) = (args.next(), args.next()) else {
        eprintln!("usage: buckminster-ffi-dump <output-path>");
        std::process::exit(1);
    };
    std::fs::write(&path, dump_json())
        .unwrap_or_else(|error| panic!("failed to write {path}: {error}"));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parsed() -> serde_json::Value {
        serde_json::from_str(&dump_json()).expect("the dump is valid JSON")
    }

    fn names_of(value: &serde_json::Value, section: &str, key: &str) -> Vec<String> {
        value[section]
            .as_array()
            .expect("section is an array")
            .iter()
            .map(|entry| entry[key].as_str().expect("entry has the key").to_string())
            .collect()
    }

    #[test]
    fn dump_is_deterministic_and_sorted() {
        assert_eq!(dump_json(), dump_json());
        let value = parsed();
        for section in ["exports", "structs", "enums", "objects"] {
            let keys: Vec<(String, String)> = value[section]
                .as_array()
                .expect("section is an array")
                .iter()
                .map(|entry| {
                    (
                        entry["crate_name"]
                            .as_str()
                            .expect("entry has crate_name")
                            .to_string(),
                        entry["name"].as_str().expect("entry has name").to_string(),
                    )
                })
                .collect();
            let mut sorted = keys.clone();
            sorted.sort();
            assert_eq!(keys, sorted, "{section} not sorted by (crate_name, name)");
        }
    }

    #[test]
    fn dump_contains_the_pilot_exports() {
        let value = parsed();
        let symbols = names_of(&value, "exports", "symbol");
        for expected in [
            "buckminster_add",
            "buckminster_demesne_create",
            "buckminster_demesne_destroy",
            "buckminster_demesne_test_log_then_panic",
            "buckminster_demesne_test_panic",
            "buckminster_globals_init",
            "buckminster_globals_shutdown",
            "buckminster_globals_tick",
            "buckminster_test_panic",
        ] {
            assert!(
                symbols.iter().any(|symbol| symbol == expected),
                "missing export {expected} (have: {symbols:?})"
            );
        }
    }

    #[test]
    fn dump_records_the_pilot_signature_and_handle_identity() {
        let value = parsed();
        let exports = value["exports"].as_array().expect("exports is an array");
        let probe = exports
            .iter()
            .find(|entry| entry["symbol"] == "buckminster_demesne_test_panic")
            .expect("buckminster_demesne_test_panic present");
        let raw: Vec<(String, String)> = probe["raw_params"]
            .as_array()
            .expect("raw_params is an array")
            .iter()
            .map(|param| {
                (
                    param["name"].as_str().expect("param name").to_string(),
                    param["ty"]["kind"]
                        .as_str()
                        .expect("param kind")
                        .to_string(),
                )
            })
            .collect();
        assert_eq!(raw, vec![("demesne".to_string(), "scalar".to_string())]);
        // The out-param/named-return encoding, pinned against buckminster_globals_tick (dt scalar in, tick_count out through a mut_ptr_scalar, return named).
        let tick = exports
            .iter()
            .find(|entry| entry["symbol"] == "buckminster_globals_tick")
            .expect("buckminster_globals_tick present");
        let tick_raw: Vec<(String, String)> = tick["raw_params"]
            .as_array()
            .expect("raw_params is an array")
            .iter()
            .map(|param| {
                (
                    param["name"].as_str().expect("param name").to_string(),
                    param["ty"]["kind"]
                        .as_str()
                        .expect("param kind")
                        .to_string(),
                )
            })
            .collect();
        assert_eq!(
            tick_raw,
            vec![
                ("dt".to_string(), "scalar".to_string()),
                ("out_tick_count".to_string(), "mut_ptr_scalar".to_string()),
            ]
        );
        assert_eq!(tick["returns"][0]["name"], "tick_count");
        // The raw layer is plain u64 (asserted above); semantically the handle carries its marker's identity, which is what lets the emitter name a typed C# handle.
        assert_eq!(probe["params"][0]["ty"]["kind"], "rid");
        assert_eq!(probe["params"][0]["ty"]["crate_name"], "buckminster-core");
        assert_eq!(probe["params"][0]["ty"]["name"], "Demesne");

        // A handle owned by a non-core crate.
        let window = exports
            .iter()
            .find(|entry| entry["symbol"] == "buckminster_window_destroy")
            .expect("buckminster_window_destroy present");
        assert_eq!(window["params"][0]["ty"]["kind"], "rid");
        assert_eq!(
            window["params"][0]["ty"]["crate_name"],
            "buckminster-host-desktop"
        );
        assert_eq!(window["params"][0]["ty"]["name"], "Window");

        // The load-bearing case: an export in host-desktop taking a handle core owns. Both assertions above hold even if the macro recorded the EXPORTING crate, because owner and exporter coincide there; this is the one that fails if identity stops following the marker -- and it decides which assembly the generated C# handle is declared in.
        let cross = exports
            .iter()
            .find(|entry| entry["symbol"] == "buckminster_test_host_handle_probe")
            .expect("buckminster_test_host_handle_probe present");
        assert_eq!(cross["crate_name"], "buckminster-host-desktop");
        assert_eq!(cross["params"][0]["ty"]["crate_name"], "buckminster-core");
        assert_eq!(cross["params"][0]["ty"]["name"], "Demesne");
        // Doc comments written ABOVE the attribute must still flow into the dump (attribute macros see sibling attrs); the emitter turns them into C# XML docs.
        assert!(
            !probe["docs"]
                .as_array()
                .expect("docs is an array")
                .is_empty(),
            "demesne_test_panic's doc comment should reach the dump"
        );
    }

    // The object join table: each RLL child's methods, kinds, and export names -- plus the name-stability pin that the conversion to #[buckminster_object] left every render_* symbol in place (C# call sites and tests bind these by name).
    #[test]
    fn dump_records_the_rll_objects_and_keeps_their_export_names() {
        let value = parsed();
        let objects = value["objects"].as_array().expect("objects is an array");
        let methods_of =
            |name: &str, cs_class: serde_json::Value| -> Vec<(String, String, String)> {
                let object = objects
                    .iter()
                    .find(|entry| entry["name"] == name)
                    .unwrap_or_else(|| panic!("object {name} present"));
                assert_eq!(object["crate_name"], "buckminster-rll");
                assert_eq!(object["parent_crate"], "buckminster-core");
                assert_eq!(object["parent_name"], "Demesne");
                assert_eq!(object["cs_class"], cs_class);
                object["methods"]
                    .as_array()
                    .expect("methods is an array")
                    .iter()
                    .map(|method| {
                        (
                            method["name"].as_str().expect("method name").to_string(),
                            method["kind"].as_str().expect("method kind").to_string(),
                            method["export"]
                                .as_str()
                                .expect("method export")
                                .to_string(),
                        )
                    })
                    .collect()
            };
        // Surface's rust_only create is deliberately absent from the join table: it has no export. Surface is also the one object with a C# class (the cs_class flag, name derived from the prefix); textures/encoders stay Native.*-only until M8 reshapes them.
        assert_eq!(
            methods_of("Surface", serde_json::Value::from("RenderSurface")),
            vec![
                (
                    "configure".into(),
                    "method".into(),
                    "render_surface_configure".into()
                ),
                (
                    "clear".into(),
                    "method".into(),
                    "render_surface_clear".into()
                ),
                (
                    "destroy".into(),
                    "destroy".into(),
                    "render_surface_destroy".into()
                ),
            ]
        );
        assert_eq!(
            methods_of("Texture", serde_json::Value::Null),
            vec![
                (
                    "create".into(),
                    "create".into(),
                    "render_texture_create".into()
                ),
                (
                    "read_rgba8".into(),
                    "method".into(),
                    "render_texture_read_rgba8".into()
                ),
                (
                    "destroy".into(),
                    "destroy".into(),
                    "render_texture_destroy".into()
                ),
            ]
        );
        assert_eq!(
            methods_of("Encoder", serde_json::Value::Null),
            vec![
                (
                    "create".into(),
                    "create".into(),
                    "render_encoder_create".into()
                ),
                (
                    "clear_pass".into(),
                    "method".into(),
                    "render_encoder_clear_pass".into()
                ),
                (
                    "submit".into(),
                    "consume".into(),
                    "render_encoder_submit".into()
                ),
            ]
        );
        let symbols = names_of(&value, "exports", "symbol");
        for expected in [
            "buckminster_render_surface_configure",
            "buckminster_render_surface_clear",
            "buckminster_render_surface_destroy",
            "buckminster_render_texture_create",
            "buckminster_render_texture_destroy",
            "buckminster_render_texture_read_rgba8",
            "buckminster_render_encoder_create",
            "buckminster_render_encoder_clear_pass",
            "buckminster_render_encoder_submit",
        ] {
            assert!(
                symbols.iter().any(|symbol| symbol == expected),
                "missing export {expected} (have: {symbols:?})"
            );
        }
    }

    #[test]
    fn dump_contains_the_host_desktop_probe() {
        let value = parsed();
        let exports = value["exports"].as_array().expect("exports is an array");
        let probe = exports
            .iter()
            .find(|entry| entry["symbol"] == "buckminster_test_host_probe")
            .expect("buckminster_test_host_probe present");
        // The crate_name is what routes this export to the host-desktop assembly in ffigen's crate mapping; a wrong or missing name would silently merge it into core's bindings.
        assert_eq!(probe["crate_name"], "buckminster-host-desktop");
    }

    #[test]
    fn dump_contains_the_pilot_mirrors() {
        let value = parsed();
        let structs = names_of(&value, "structs", "name");
        assert!(
            structs.iter().any(|name| name == "EngineConfig"),
            "missing EngineConfig (have: {structs:?})"
        );
        let engine_config = value["structs"]
            .as_array()
            .expect("structs is an array")
            .iter()
            .find(|entry| entry["name"] == "EngineConfig")
            .expect("EngineConfig present");
        assert_eq!(engine_config["public"], true);
        assert_eq!(engine_config["fields"].as_array().expect("fields").len(), 4);
        // The whole typed-field vocabulary turns on mirror fields reaching the dump with a resolvable name: an enum field on a plain mirror, a nested struct field on an event.
        let level_max = engine_config["fields"]
            .as_array()
            .expect("fields")
            .iter()
            .find(|field| field["name"] == "log_level_max")
            .expect("log_level_max present");
        assert_eq!(level_max["ty"]["kind"], "mirror");
        assert_eq!(level_max["ty"]["name"], "LogLevelFilter");
        let nested = value["structs"]
            .as_array()
            .expect("structs is an array")
            .iter()
            .find(|entry| entry["name"] == "EventTestNested")
            .expect("EventTestNested present");
        let inner = nested["fields"]
            .as_array()
            .expect("fields")
            .iter()
            .find(|field| field["name"] == "inner")
            .expect("inner present");
        assert_eq!(inner["ty"]["kind"], "mirror");
        assert_eq!(inner["ty"]["name"], "TestInner");

        let enums = value["enums"].as_array().expect("enums is an array");
        let ffi_code = enums
            .iter()
            .find(|entry| entry["name"] == "FfiCode")
            .expect("FfiCode present");
        assert_eq!(ffi_code["variants"].as_array().expect("variants").len(), 5);
        assert_eq!(ffi_code["repr"], "i32");
        let key_code = enums
            .iter()
            .find(|entry| entry["name"] == "KeyCode")
            .expect("KeyCode present");
        assert_eq!(
            key_code["variants"].as_array().expect("variants").len(),
            195
        );
        assert_eq!(key_code["public"], true);
        assert_eq!(key_code["flags"], false);
        let key_modifiers = enums
            .iter()
            .find(|entry| entry["name"] == "KeyModifiers")
            .expect("KeyModifiers present");
        assert_eq!(key_modifiers["flags"], true);
        assert_eq!(key_modifiers["public"], true);
        // A flags enum is recorded as one, and a Flags<E> field reads as a mirror of the BIT ENUM's name -- the emitter resolves the set semantics from the enum record.
        let test_bits = enums
            .iter()
            .find(|entry| entry["name"] == "TestBits")
            .expect("TestBits present");
        assert_eq!(test_bits["flags"], true);
        assert_eq!(test_bits["repr"], "u32");
        let structs = value["structs"].as_array().expect("structs is an array");
        let bits_field = structs
            .iter()
            .find(|entry| entry["name"] == "TestInner")
            .expect("TestInner present")["fields"]
            .as_array()
            .expect("fields")
            .iter()
            .find(|field| field["name"] == "bits")
            .expect("bits present");
        assert_eq!(bits_field["ty"]["kind"], "mirror");
        assert_eq!(bits_field["ty"]["name"], "TestBits");
    }

    #[test]
    fn event_structs_carry_type_ids_and_plain_structs_do_not() {
        let value = parsed();
        let structs = value["structs"].as_array().expect("structs is an array");
        for (name, expect_id) in [
            ("EventKey", true),
            ("EventWindowResized", true),
            ("EventWindowCloseRequested", true),
            ("EventWindowFocusChanged", true),
            ("EngineConfig", false),
        ] {
            let entry = structs
                .iter()
                .find(|entry| entry["name"] == name)
                .unwrap_or_else(|| panic!("struct {name} missing from the dump"));
            if expect_id {
                let id = entry["type_id"]
                    .as_str()
                    .unwrap_or_else(|| panic!("{name} should carry a hex type_id string"));
                assert!(
                    id.starts_with("0x") && id.len() == 18,
                    "{name} type_id {id} is not 0x + 16 hex digits"
                );
            } else {
                assert!(
                    entry["type_id"].is_null(),
                    "{name} should have a null type_id"
                );
            }
        }
    }

    #[test]
    #[should_panic(expected = "event type id collision")]
    fn colliding_event_ids_are_a_loud_error() {
        static A: MetaStruct = MetaStruct {
            crate_name: "crate-a",
            name: "EventSame",
            docs: &[],
            public: false,
            type_id: Some(7),
            fields: &[],
        };
        static B: MetaStruct = MetaStruct {
            crate_name: "crate-b",
            name: "EventOther",
            docs: &[],
            public: false,
            type_id: Some(7),
            fields: &[],
        };
        validate_event_ids(&[&A, &B]);
    }
}
