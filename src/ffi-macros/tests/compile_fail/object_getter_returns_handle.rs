use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
struct WidgetCtx;
struct Rid<M>(u64, core::marker::PhantomData<M>);
mod handle {
    pub struct Widget;
}

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl WidgetEntry {
    #[object(getter)]
    fn sibling(&mut self, widget: Rid<handle::Widget>, ctx: WidgetCtx) -> Rid<handle::Widget> {
        widget
    }
}

fn main() {}
