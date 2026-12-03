use buckminster_ffi_macros::buckminster_object;

struct WidgetEntry;
struct PartEntry;
struct WidgetCtx;
struct Rid<M>(u64, core::marker::PhantomData<M>);
struct FfiError;
mod handle {
    pub struct Widget;
    pub struct Part;
}

#[buckminster_object(prefix = render_widget, marker = crate::handle::Widget, access = crate::render::widget_children)]
impl WidgetEntry {
    fn absorb(&mut self, widget: Rid<handle::Widget>, ctx: WidgetCtx, #[buckminster(consumes)] parts: Vec<PartEntry>) -> Result<(), FfiError> {
        Ok(())
    }
}

fn main() {}
