"""Strict walkers for the generators' JSON dump artifacts, shared by ffigen and apigen: every accessor validates shape and raises a loud SchemaError with a `where` breadcrumb, so schema drift between a dump producer and its consumer never parses into garbage."""


class SchemaError(Exception):
    """A dump artifact whose shape disagrees with what the consumer expects."""


def expect_str(data: dict[str, object], key: str, where: str) -> str:
    value = data.get(key)
    if not isinstance(value, str):
        raise SchemaError(f"{where}: expected string '{key}', got {value!r}")
    return value


def expect_str_or_null(data: dict[str, object], key: str, where: str) -> str | None:
    value = data.get(key)
    if value is not None and not isinstance(value, str):
        raise SchemaError(f"{where}: expected string-or-null '{key}', got {value!r}")
    return value


def expect_bool(data: dict[str, object], key: str, where: str) -> bool:
    value = data.get(key)
    if not isinstance(value, bool):
        raise SchemaError(f"{where}: expected bool '{key}', got {value!r}")
    return value


def expect_int(data: dict[str, object], key: str, where: str) -> int:
    value = data.get(key)
    if not isinstance(value, int) or isinstance(value, bool):
        raise SchemaError(f"{where}: expected int '{key}', got {value!r}")
    return value


def expect_list(data: dict[str, object], key: str, where: str) -> list[dict[str, object]]:
    value = data.get(key)
    if not isinstance(value, list):
        raise SchemaError(f"{where}: expected list '{key}', got {value!r}")
    items: list[dict[str, object]] = []
    for entry in value:  # pyright: ignore[reportUnknownVariableType]
        if not isinstance(entry, dict):
            raise SchemaError(f"{where}: '{key}' entries must be objects, got {entry!r}")
        items.append({str(k): v for k, v in entry.items()})  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
    return items


def expect_str_list(data: dict[str, object], key: str, where: str) -> tuple[str, ...]:
    value = data.get(key)
    if not isinstance(value, list):
        raise SchemaError(f"{where}: expected string list '{key}', got {value!r}")
    result: list[str] = []
    for entry in value:  # pyright: ignore[reportUnknownVariableType]
        if not isinstance(entry, str):
            raise SchemaError(f"{where}: '{key}' entries must be strings, got {entry!r}")
        result.append(entry)
    return tuple(result)


def expect_obj(data: dict[str, object], key: str, where: str) -> dict[str, object]:
    value = data.get(key)
    if not isinstance(value, dict):
        raise SchemaError(f"{where}: expected object '{key}', got {value!r}")
    return {str(k): v for k, v in value.items()}  # pyright: ignore[reportUnknownVariableType, reportUnknownArgumentType]
