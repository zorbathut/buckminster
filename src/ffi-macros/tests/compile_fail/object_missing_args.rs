use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;

#[buckminster_object(prefix = render_widget)]
impl WidgetEntry {}

fn main() {}
