use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
trait Poke {}

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl Poke for WidgetEntry {}

fn main() {}
