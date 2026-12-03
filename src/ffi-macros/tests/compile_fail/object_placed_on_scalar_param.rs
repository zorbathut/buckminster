use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
struct WidgetCtx;

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl WidgetEntry {
    #[object(create(on = count, name = make_widget))]
    fn create(ctx: WidgetCtx, count: u32) -> WidgetEntry {
        WidgetEntry
    }
}

fn main() {}
