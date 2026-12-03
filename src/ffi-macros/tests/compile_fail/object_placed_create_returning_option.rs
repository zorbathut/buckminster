use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
struct WidgetCtx;
struct Device;

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl WidgetEntry {
    #[object(create(on = Device, name = create_widget))]
    fn create(ctx: WidgetCtx) -> Option<WidgetEntry> {
        None
    }
}

fn main() {}
