"""Unit tests for vectorgen: which structs are family members, the shapes their names require, and what the C# emitter writes for them."""

# pyright: reportPrivateUsage=false

import dataclasses
import unittest

from lib import ffigen
from lib import vectorgen


def _scalar(name: str, scalar: str) -> ffigen.Field:
    return ffigen.Field(name=name, ty=ffigen.TypeRef(kind="scalar", scalar=scalar), docs=())


def _mirror(name: str, mirror: str) -> ffigen.Field:
    return ffigen.Field(name=name, ty=ffigen.TypeRef(kind="mirror", mirror_name=mirror), docs=())


def _struct(name: str, fields: tuple[ffigen.Field, ...]) -> ffigen.Struct:
    return ffigen.Struct(name=name, crate=vectorgen.HOME_CRATE, docs=(), audience="game", type_id=None, fields=fields, extended=True, closed=False, tail=False)


_VECTOR2F = _struct("Vector2F", (_scalar("x", "f32"), _scalar("y", "f32")))
_VECTOR3U = _struct("Vector3U", (_scalar("x", "u32"), _scalar("y", "u32"), _scalar("z", "u32")))
_RECT2F = _struct("Rect2F", (_mirror("min", "Vector2F"), _mirror("max", "Vector2F")))
_COLOR = _struct("Color", (_scalar("r", "f32"), _scalar("g", "f32"), _scalar("b", "f32"), _scalar("a", "f32")))


class Members(unittest.TestCase):
    def test_family_names_are_members_and_others_are_not(self) -> None:
        found = vectorgen.members([_VECTOR3U, _COLOR, _RECT2F, _VECTOR2F])
        self.assertEqual(sorted((m.name, m.family, m.dimension, m.kind) for m in found.values()), [("Rect2F", "rect", 2, "F"), ("Vector2F", "vector", 2, "F"), ("Vector3U", "vector", 3, "U")])

    def test_a_vector_whose_fields_disagree_with_its_name_is_refused(self) -> None:
        cases = {
            "missing": _struct("Vector3F", (_scalar("x", "f32"), _scalar("y", "f32"))),
            "mistyped": _struct("Vector2F", (_scalar("x", "f32"), _scalar("y", "f64"))),
            "misnamed": _struct("Vector2F", (_scalar("x", "f32"), _scalar("z", "f32"))),
        }
        for label, struct in cases.items():
            with self.subTest(label), self.assertRaisesRegex(vectorgen.FamilyError, f"'{struct.name}'.*its name says fields"):
                vectorgen.members([struct])

    def test_a_rect_whose_corners_are_not_its_vector_is_refused(self) -> None:
        with self.assertRaisesRegex(vectorgen.FamilyError, "'Rect2F'.*its name says fields"):
            vectorgen.members([_struct("Rect2F", (_mirror("min", "Vector2D"), _mirror("max", "Vector2F")))])

    def test_a_family_name_outside_general_is_refused(self) -> None:
        with self.assertRaisesRegex(vectorgen.FamilyError, "'Vector2F' \\(crate buckminster-ui\\).*belong to"):
            vectorgen.members([dataclasses.replace(_VECTOR2F, crate="buckminster-ui")])

    def test_an_unknown_kind_or_dimension_is_refused(self) -> None:
        with self.assertRaisesRegex(vectorgen.FamilyError, "kind letter 'Q'"):
            vectorgen.members([_struct("Vector2Q", (_scalar("x", "i64"), _scalar("y", "i64")))])
        with self.assertRaisesRegex(vectorgen.FamilyError, "dimension 5"):
            vectorgen.members([_struct("Vector5F", tuple(_scalar(axis, "f32") for axis in "xyzwv"))])

    def test_a_member_must_be_public_and_extended(self) -> None:
        for label, struct in {"internal": dataclasses.replace(_VECTOR2F, audience="binding"), "not extended": dataclasses.replace(_VECTOR2F, extended=False)}.items():
            with self.subTest(label), self.assertRaisesRegex(vectorgen.FamilyError, "must be #\\[buckminster_struct\\(audience = \"game\", extended\\)\\]"):
                vectorgen.members([struct])


class EmitCs(unittest.TestCase):
    def test_a_float_vector_gets_operators_constants_and_min_max(self) -> None:
        emitted = vectorgen.emit_cs(vectorgen.members([_VECTOR2F])["Vector2F"], "Buckminster")
        self.assertIn("public readonly partial record struct Vector2F", emitted)
        self.assertIn("public static Vector2F operator +(Vector2F a, Vector2F b)", emitted)
        self.assertIn("return new Vector2F(a.X + b.X, a.Y + b.Y);", emitted)
        self.assertIn("public static Vector2F operator *(float s, Vector2F a)", emitted)
        self.assertIn("public static Vector2F operator -(Vector2F a)", emitted)
        self.assertIn("public static Vector2F UnitY", emitted)
        self.assertIn("return new Vector2F(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));", emitted)
        self.assertNotIn("unchecked", emitted)

    def test_a_float_vector_gets_length_and_normalized_refusing_no_direction(self) -> None:
        emitted = vectorgen.emit_cs(vectorgen.members([_VECTOR2F])["Vector2F"], "Buckminster")
        self.assertIn("public float Length", emitted)
        self.assertIn("return MathF.Sqrt(X * X + Y * Y);", emitted)
        self.assertIn("public Vector2F Normalized()", emitted)
        self.assertIn("throw new InvalidOperationException(", emitted)
        self.assertIn("using System;", emitted)

    def test_an_unsigned_vector_wraps_and_has_no_negation(self) -> None:
        emitted = vectorgen.emit_cs(vectorgen.members([_VECTOR3U])["Vector3U"], "Buckminster")
        self.assertIn("return new Vector3U(unchecked(a.X - b.X), unchecked(a.Y - b.Y), unchecked(a.Z - b.Z));", emitted)
        self.assertNotIn("operator -(Vector3U a)", emitted)
        self.assertNotIn("Length", emitted)
        self.assertNotIn("Normalized", emitted)

    def test_a_rect_gets_size_and_from_min_size(self) -> None:
        emitted = vectorgen.emit_cs(vectorgen.members([_RECT2F, _VECTOR2F])["Rect2F"], "Buckminster")
        self.assertIn("public Vector2F Size", emitted)
        self.assertIn("return Max - Min;", emitted)
        self.assertIn("public static Rect2F FromMinSize(Vector2F min, Vector2F size)", emitted)
        self.assertNotIn("using System;", emitted)


if __name__ == "__main__":
    unittest.main()
