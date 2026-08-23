use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children, flavor = spicy)]
impl WidgetEntry {}

fn main() {}
