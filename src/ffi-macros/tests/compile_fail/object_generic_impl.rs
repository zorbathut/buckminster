use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry<T>(T);

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl<T> WidgetEntry<T> {}

fn main() {}
