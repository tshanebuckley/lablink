"""Messages: YAML with inline documentation.

A message is plain YAML. What a field means is written as a comment on its line (or on the lines
directly above it), so the documentation travels with the data and stays readable as text:

    lablink: 1
    kind: recap.metadata          # which application message this is
    kind_version: 1
    # Slide metadata scanned at the microscope.
    fields:
      viral_strain: KOS           # Virus strain the culture was infected with.
      moi: 1                      # Multiplicity of infection (infectious units per cell).
      # Age of the organoid when it was fixed,
      # in days.
      organoid_age_days: 79

`parse` gives the values (as YAML) and each field's documentation; `compose` writes such a text.
Values are text, numbers, true / false or null. A receiver ignores keys it does not know.
"""

from __future__ import annotations

import re
from dataclasses import dataclass, field
from typing import Any

import yaml

ENVELOPE = 1
_KEY = re.compile(r"^( *)([A-Za-z_][A-Za-z0-9_.-]*) *:(.*)$")


class MessageError(ValueError):
    """Not a lablink message."""


class _Loader(yaml.SafeLoader):
    """YAML as a lablink message means it (SPEC section 7), the same in every wrapper: an unquoted
    value is null, true / false, a decimal number, or else text. Plain YAML 1.1 would also make a
    date of 2026-12-18, 750 of 12:30, 8 of 010 and true of yes: here those stay text."""


_Loader.yaml_implicit_resolvers = {}
_Loader.add_implicit_resolver("tag:yaml.org,2002:null", re.compile(r"^(?:~|[Nn][Uu][Ll][Ll]|)$"), ["~", "n", "N", ""])
_Loader.add_implicit_resolver(
    "tag:yaml.org,2002:bool", re.compile(r"^(?:[Tt][Rr][Uu][Ee]|[Ff][Aa][Ll][Ss][Ee])$"), list("tTfF")
)
_Loader.add_implicit_resolver("tag:yaml.org,2002:int", re.compile(r"^[-+]?[0-9]+$"), list("-+0123456789"))
_Loader.add_implicit_resolver(
    "tag:yaml.org,2002:float",
    re.compile(r"^[-+]?(?:[0-9]+\.[0-9]*|\.[0-9]+|[0-9]+)(?:[eE][-+]?[0-9]+)?$"),
    list("-+0123456789."),
)
_Loader.add_constructor("tag:yaml.org,2002:int", lambda loader, node: int(loader.construct_scalar(node)))
_Loader.add_constructor("tag:yaml.org,2002:float", lambda loader, node: float(loader.construct_scalar(node)))


@dataclass
class Document:
    kind: str
    fields: dict[str, Any] = field(default_factory=dict)
    docs: dict[str, str] = field(default_factory=dict)  # field -> its documentation
    description: str = ""  # the documentation of the message as a whole
    kind_version: int = 1
    sent_by: str = ""

    def text(self) -> str:
        return compose(self.kind, self.fields, self.docs, self.description, self.kind_version, self.sent_by)


def _scalar(v: Any) -> str:
    if v is not None and not isinstance(v, (str, int, float, bool)):
        raise MessageError(f"a field's value is text, a number, true / false or null, not {type(v).__name__}")
    return (
        yaml.safe_dump(v, default_flow_style=True, allow_unicode=True, width=10_000).strip().removesuffix("...").strip()
    )


def compose(kind: str, fields: dict[str, Any], docs: dict[str, str] | None = None, description: str = "",
            kind_version: int = 1, sent_by: str = "") -> str:  # fmt: skip
    """The YAML text of a message. docs: {field: what it means}, written as a comment on the field's
    line (above it when it has several lines)."""
    docs = docs or {}
    out = [f"lablink: {ENVELOPE}", f"kind: {_scalar(kind)}", f"kind_version: {int(kind_version)}"]
    if sent_by:
        out.append(f"sent_by: {_scalar(sent_by)}")
    out += [f"# {line}" for line in description.strip().splitlines()]
    out.append("fields:" if fields else "fields: {}")
    for name, value in fields.items():
        if not _KEY.match(f"{name}:"):
            raise MessageError(f"field name {name!r}: letters, digits, '_', '.' and '-', starting with a letter")
        doc = [d.strip() for d in str(docs.get(name, "")).strip().splitlines() if d.strip()]
        line = f"  {name}: {_scalar(value)}"
        if len(doc) == 1:
            line += f"  # {doc[0]}"
        else:
            out += [f"  # {d}" for d in doc]
        out.append(line)
    return "\n".join(out) + "\n"


def _comment(rest: str) -> str:
    """The comment at the end of a `key: value  # comment` line (a # inside quotes is not one)."""
    quote = None
    for i, ch in enumerate(rest):
        if quote:
            quote = None if ch == quote else quote
        elif ch in "\"'":
            quote = ch
        elif ch == "#" and (i == 0 or rest[i - 1] in " \t"):
            return rest[i + 1 :].strip()
    return ""


def parse(text: str) -> Document:
    """A message's values and documentation. Raises MessageError if it is not a lablink message."""
    try:
        data = yaml.load(text, Loader=_Loader)  # (a SafeLoader with fewer implicit types)
    except yaml.YAMLError as e:
        raise MessageError(f"not valid YAML: {e}") from e
    if not isinstance(data, dict) or data.get("lablink") != ENVELOPE:
        raise MessageError("not a lablink message: it needs a first line `lablink: 1`")
    if not isinstance(data.get("kind"), str) or not data["kind"]:
        raise MessageError("a message needs a `kind`")
    fields = data.get("fields") or {}
    if not isinstance(fields, dict):
        raise MessageError("`fields` must be a mapping")
    for k, v in fields.items():
        if v is not None and not isinstance(v, (str, int, float, bool)):
            raise MessageError(f"field {k}: its value is text, a number, true / false or null")
    doc = Document(kind=data["kind"], fields={str(k): v for k, v in fields.items()},
                   kind_version=int(data.get("kind_version") or 1), sent_by=str(data.get("sent_by") or ""))  # fmt: skip
    # the documentation: comments above `fields:` describe the message; in the fields block, a comment
    # on a field's line or on the lines directly above it describes that field
    above: list[str] = []
    in_fields = False
    described: list[str] = []
    for raw in text.splitlines():
        line = raw.rstrip()
        stripped = line.strip()
        if stripped.startswith("#"):
            above.append(stripped[1:].strip())
            continue
        m = _KEY.match(line)
        if not stripped or m is None:
            above = []
            continue
        indent, key, rest = len(m.group(1)), m.group(2), m.group(3)
        if indent == 0:
            in_fields = key == "fields"
            if in_fields:
                described = above
        elif in_fields and key in doc.fields:
            note = " ".join(above + ([_comment(rest)] if _comment(rest) else []))
            if note:
                doc.docs[key] = note
        above = []
    doc.description = " ".join(described)
    return doc
