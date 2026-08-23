use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
struct WidgetCtx;

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl WidgetEntry {
    #[object(consume)]
    fn submit(&mut self, widget: u64, ctx: WidgetCtx) {}
}

fn main() {}
