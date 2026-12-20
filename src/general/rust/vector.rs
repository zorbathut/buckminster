//! The vector and rect families, `Vector{2,3,4}{F,D,I,U}` and `Rect{2,3}{F,D,I,U}`: F is f32, D f64, I i32 and U u32. Plain data in Rust; bindings emit them as immutable value types with component constructors, and the C# arithmetic is generated from vectorgen's op table (tools/lib/vectorgen.py), so Rust arithmetic, when added, follows its semantics (integer ops wrap).

use buckminster_core::ffi::buckminster_struct;

/// A 2-component vector of floats.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector2F {
    pub x: f32,
    pub y: f32,
}

/// A 2-component vector of doubles.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector2D {
    pub x: f64,
    pub y: f64,
}

/// A 2-component vector of signed 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector2I {
    pub x: i32,
    pub y: i32,
}

/// A 2-component vector of unsigned 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector2U {
    pub x: u32,
    pub y: u32,
}

/// A 3-component vector of floats.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector3F {
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

/// A 3-component vector of doubles.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector3D {
    pub x: f64,
    pub y: f64,
    pub z: f64,
}

/// A 3-component vector of signed 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector3I {
    pub x: i32,
    pub y: i32,
    pub z: i32,
}

/// A 3-component vector of unsigned 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector3U {
    pub x: u32,
    pub y: u32,
    pub z: u32,
}

/// A 4-component vector of floats.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector4F {
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub w: f32,
}

/// A 4-component vector of doubles.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Vector4D {
    pub x: f64,
    pub y: f64,
    pub z: f64,
    pub w: f64,
}

/// A 4-component vector of signed 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector4I {
    pub x: i32,
    pub y: i32,
    pub z: i32,
    pub w: i32,
}

/// A 4-component vector of unsigned 32-bit integers.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Vector4U {
    pub x: u32,
    pub y: u32,
    pub z: u32,
    pub w: u32,
}

/// A rectangle of floats, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rect2F {
    /// The low corner, included.
    pub min: Vector2F,
    /// The high corner, excluded.
    pub max: Vector2F,
}

/// A rectangle of doubles, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rect2D {
    /// The low corner, included.
    pub min: Vector2D,
    /// The high corner, excluded.
    pub max: Vector2D,
}

/// A rectangle of signed 32-bit integers, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Rect2I {
    /// The low corner, included.
    pub min: Vector2I,
    /// The high corner, excluded.
    pub max: Vector2I,
}

/// A rectangle of unsigned 32-bit integers, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Rect2U {
    /// The low corner, included.
    pub min: Vector2U,
    /// The high corner, excluded.
    pub max: Vector2U,
}

/// An axis-aligned box of floats, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rect3F {
    /// The low corner, included.
    pub min: Vector3F,
    /// The high corner, excluded.
    pub max: Vector3F,
}

/// An axis-aligned box of doubles, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Rect3D {
    /// The low corner, included.
    pub min: Vector3D,
    /// The high corner, excluded.
    pub max: Vector3D,
}

/// An axis-aligned box of signed 32-bit integers, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Rect3I {
    /// The low corner, included.
    pub min: Vector3I,
    /// The high corner, excluded.
    pub max: Vector3I,
}

/// An axis-aligned box of unsigned 32-bit integers, half-open: it covers [min, max) on each axis, so adjacent ones share no point and tile exactly.
#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Rect3U {
    /// The low corner, included.
    pub min: Vector3U,
    /// The high corner, excluded.
    pub max: Vector3U,
}
