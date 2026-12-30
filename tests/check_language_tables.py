"""Check the four shipped language tables in the source tree or staged plugin."""

import argparse
import json
import re
import sys
import unicodedata
from pathlib import Path


LOCALES = ("zh-CN", "ja-JP", "ko-KR", "en-US")
SOURCE_LANG_DIR = Path(__file__).resolve().parents[1] / "assets" / "lang"
BRACED_TEXT = re.compile(r"\{\{|\}\}|\{([^{}]+)\}")
# Check common simplified forms that differ from Japanese kanji and project terminology.
CHINESE_IN_JAPANESE = re.compile(
    r"[为传关击员启图场备头奖对层开录总户扩档标样测灭码签类级组终经给统罗联药规视觉"
    r"认设识译语请读调败质资赶车转轻过这进远键间队际隐顶项预风飞验龙门闭围选载帧]"
    r"|房主|客人|重生点|苦无"
)
# Exact exceptions for shared Japanese labels and any reviewed names containing Han.
REVIEWED_HAN_TEXT = {
    "ja-JP": {
        "common.seconds": "{0}秒",
        "hud.gather_active": "召集中（{0}秒）",
        "settings.balance.fixed": "固定",
        "settings.font.large": "大",
        "settings.font.small": "小",
        "ui.lobby.player_count": "{count}/{max}人",
        "ui.lobby.search_result": "{0} · {1}/{2}人 · {3} · {4} · {5}",
    },
}


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key {key!r}")
        result[key] = value
    return result


def text_issue(value):
    if not isinstance(value, str) or not value.strip():
        return "expected a nonempty string"
    if "\ufffd" in value or "???" in value:
        return "possible encoding replacement"
    for char in value:
        if unicodedata.category(char) in {"Cc", "Cf", "Cs", "Zl", "Zp"}:
            return f"unexpected control character U+{ord(char):04X}"
    return None


def load_table(path, locale):
    table = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique_object)
    if not isinstance(table, dict) or table.get("locale") != locale:
        raise ValueError(f"expected locale {locale!r}")
    for field in ("displayName", "version"):
        if issue := text_issue(table.get(field)):
            raise ValueError(f"{field}: {issue}")
    if not isinstance(table.get("strings"), dict) or not table["strings"]:
        raise ValueError("expected a nonempty strings object")
    return table["strings"]


def tokens(value):
    return {match[1] for match in BRACED_TEXT.finditer(value) if match[1] is not None}


def letters(value):
    return "".join(char for char in BRACED_TEXT.sub("", value) if char.isalpha())


def contains_han(value):
    for char in value:
        name = unicodedata.name(char, "")
        if name.startswith(("CJK UNIFIED IDEOGRAPH-", "CJK COMPATIBILITY IDEOGRAPH-")):
            return True
    return False


def language_issue(locale, key, value, source):
    if REVIEWED_HAN_TEXT.get(locale, {}).get(key) == value:
        return None
    if locale in ("ko-KR", "en-US") and contains_han(value):
        return "unexpected Han characters"
    if locale == "ja-JP":
        if match := CHINESE_IN_JAPANESE.search(value):
            return f"possible untranslated Chinese fragment {match[0]!r}"
        if source and contains_han(value) and letters(value) == letters(source):
            return "Japanese text appears copied from zh-CN"
    return None


def check_tables(directory, expected_count):
    errors = []
    tables = {}
    for locale in LOCALES:
        try:
            tables[locale] = load_table(directory / f"{locale}.json", locale)
        except (OSError, ValueError) as exc:
            errors.append(f"{locale}: {exc}")

    reference = tables.get("zh-CN", {})
    for locale, table in tables.items():
        if expected_count is not None and len(table) != expected_count:
            errors.append(f"{locale}: expected {expected_count} keys, found {len(table)}")
        if list(table) != sorted(table):
            errors.append(f"{locale}: keys are out of order")
        if reference:
            for key in sorted(reference.keys() - table.keys()):
                errors.append(f"{locale}: missing key {key!r}")
            for key in sorted(table.keys() - reference.keys()):
                errors.append(f"{locale}: extra key {key!r}")

        for key, value in table.items():
            if issue := text_issue(key) or text_issue(value):
                errors.append(f"{locale}: {key!r}: {issue}")
                continue
            source = reference.get(key)
            if not isinstance(source, str):
                source = None
            if source is not None and tokens(value) != tokens(source):
                errors.append(f"{locale}: {key}: expected tokens {sorted(tokens(source))}, found {sorted(tokens(value))}")
            if issue := language_issue(locale, key, value, source):
                errors.append(f"{locale}: {key}: {issue}")
    return tables, errors


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, nargs="?", default=SOURCE_LANG_DIR)
    parser.add_argument("--expected-count", type=int, help="expected number of strings in each table")
    args = parser.parse_args()

    tables, errors = check_tables(args.directory, args.expected_count)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("Language QA passed (" + ", ".join(f"{locale}: {len(table)}" for locale, table in tables.items()) + ")")
    return 0


if __name__ == "__main__":
    sys.exit(main())
