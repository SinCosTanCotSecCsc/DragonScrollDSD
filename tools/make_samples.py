#!/usr/bin/env python3
"""Generate synthetic TES4 plugins and dictionary fixtures used by tests and the demo.

Everything here is clean-room test data: no game assets or third-party translations are included.
"""
from __future__ import annotations

import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SAMPLES = ROOT / "samples"


def zstr(value: str) -> bytes:
    return value.encode("utf-8") + b"\x00"


def sub(tag: bytes, data: bytes, force_xxxx: bool = False) -> bytes:
    if len(data) > 0xFFFF or force_xxxx:
        return b"XXXX" + struct.pack("<H", 4) + struct.pack("<I", len(data)) + tag + struct.pack("<H", 0) + data
    return tag + struct.pack("<H", len(data)) + data


def record(sig: bytes, form_id: int, subs: list[bytes], flags: int = 0, compressed: bool = False) -> bytes:
    payload = b"".join(subs)
    if compressed:
        payload = struct.pack("<I", len(payload)) + zlib.compress(payload)
        flags |= 0x40000
    header = sig + struct.pack("<I", len(payload)) + struct.pack("<I", flags) + struct.pack("<I", form_id)
    header += struct.pack("<HHHH", 0, 0, 44, 0)
    return header + payload


def group(label: bytes | int, group_type: int, children: list[bytes]) -> bytes:
    if isinstance(label, int):
        label_bytes = struct.pack("<I", label)
    else:
        assert len(label) == 4
        label_bytes = label
    payload = b"".join(children)
    return b"GRUP" + struct.pack("<I", 24 + len(payload)) + label_bytes + struct.pack("<i", group_type) + struct.pack("<HHI", 0, 0, 0) + payload


def top(sig: str, records: list[bytes]) -> bytes:
    return group(sig.encode("ascii"), 0, records)


def tes4(masters: list[str], flags: int = 0x0, author: str = "DragonScroll Samples", description: str = "Synthetic DSD test plugin") -> bytes:
    subs = [sub(b"HEDR", struct.pack("<fII", 1.70, 0, 0x1000))]
    for master in masters:
        subs.append(sub(b"MAST", zstr(master)))
        subs.append(sub(b"DATA", b"\x00" * 8))
    subs.append(sub(b"CNAM", zstr(author)))
    subs.append(sub(b"SNAM", zstr(description)))
    payload = b"".join(subs)
    header = b"TES4" + struct.pack("<I", len(payload)) + struct.pack("<I", flags) + struct.pack("<I", 0) + struct.pack("<HHHH", 0, 0, 44, 0)
    return header + payload


def trdt(response_number: int) -> bytes:
    data = bytearray(24)
    struct.pack_into("<I", data, 0, 1)
    struct.pack_into("<I", data, 4, 50)
    data[12] = response_number
    return sub(b"TRDT", bytes(data))


def make_demo_plugin() -> bytes:
    # Index 2 = this plugin itself (two masters).
    own = 0x02000000

    flor_records = [
        # Self record: FULL + RNAM (one compressed record).
        record(b"FLOR", own | 0x800, [sub(b"EDID", zstr("DeathBell01")), sub(b"FULL", zstr("Deathbell")), sub(b"RNAM", zstr("Harvest Deathbell")), sub(b"MODL", zstr("plants\\deathbell.nif"))], compressed=True),
        # Master override (index 0 -> Skyrim.esm): owner must be Skyrim.esm, local ID 0x0ABC01.
        record(b"FLOR", 0x000ABC01, [sub(b"EDID", zstr("MasterFlower")), sub(b"FULL", zstr("Master Override Flower"))]),
        # Already Chinese text, should be skipped by the pipeline.
        record(b"FLOR", own | 0x80D, [sub(b"EDID", zstr("ChineseFlower")), sub(b"FULL", zstr("龙裔之花"))]),
        # Unsupported DSD record type (KYWD FULL) must not be extracted.
        record(b"KYWD", own | 0x80E, [sub(b"EDID", zstr("TestKeyword")), sub(b"FULL", zstr("Test Keyword"))]),
        # Deleted record must be skipped.
        record(b"FLOR", own | 0x80F, [sub(b"EDID", zstr("DeletedFlower")), sub(b"FULL", zstr("Deleted Flower"))], flags=0x20),
    ]

    book_desc = "<font face='$HandwrittenFont'>\nLine one of the test book.\n\nLine two mentions <Alias=Player> and Whiterun.\n</font>"
    book_records = [
        # XXXX long subrecord is used for DESC; record itself is zlib-compressed.
        record(
            b"BOOK",
            own | 0x801,
            [
                sub(b"EDID", zstr("BookOfTesting")),
                sub(b"FULL", zstr("The Book of Testing")),
                sub(b"CNAM", zstr("Testing Notes")),
                sub(b"DESC", book_desc.encode("utf-8") + b"\x00", force_xxxx=True),
            ],
            compressed=True,
        )
    ]

    npc_records = [
        record(b"NPC_", own | 0x802, [sub(b"EDID", zstr("WhiterunGuard")), sub(b"FULL", zstr("Whiterun Guard")), sub(b"SHRT", zstr("Guard"))]),
    ]

    gmst_records = [
        record(b"GMST", own | 0x803, [sub(b"EDID", zstr("sTestGreeting")), sub(b"DATA", zstr("Hello there, traveler."))]),
        record(b"GMST", own | 0x804, [sub(b"EDID", zstr("iTestNumber")), sub(b"DATA", struct.pack("<i", 42))]),
    ]

    msg_records = [
        record(
            b"MESG",
            own | 0x805,
            [
                sub(b"EDID", zstr("TestMessage")),
                sub(b"FULL", zstr("Notice")),
                sub(b"DESC", zstr("This is a test message.")),
                sub(b"ITXT", zstr("Accept")),
                sub(b"ITXT", zstr("Decline")),
                sub(b"ITXT", zstr("")),
                sub(b"ITXT", zstr("Ask later")),
            ],
        )
    ]

    quest_records = [
        record(
            b"QUST",
            own | 0x806,
            [
                sub(b"EDID", zstr("TestQuest")),
                sub(b"FULL", zstr("A Test Quest")),
                sub(b"INDX", struct.pack("<H", 10)),
                sub(b"QSDT", b"\x01"),
                sub(b"CNAM", zstr("The quest begins.")),
                sub(b"CNAM", zstr("You found the clue.")),
                sub(b"INDX", struct.pack("<H", 20)),
                sub(b"QSDT", b"\x01"),
                sub(b"CNAM", zstr("Quest complete.")),
                sub(b"QOBJ", struct.pack("<h", 0)),
                sub(b"FNAM", b"\x00"),
                sub(b"NNAM", zstr("Find the hidden camp.")),
                sub(b"QOBJ", struct.pack("<h", 10)),
                sub(b"FNAM", b"\x00"),
                sub(b"NNAM", zstr("Return to Whiterun.")),
            ],
        )
    ]

    perk_records = [
        record(
            b"PERK",
            own | 0x807,
            [
                sub(b"EDID", zstr("TestPerk")),
                sub(b"FULL", zstr("Test Perk")),
                sub(b"DESC", zstr("A test perk description.")),
                sub(b"EPFT", b"\x04"),
                sub(b"EPF2", zstr("Choose this path.")),
                sub(b"EPF3", b"\x00\x00" + struct.pack("<H", 1)),
                sub(b"EPFT", b"\x07"),
                sub(b"EPFD", zstr("First perk text")),
                sub(b"EPFT", b"\x07"),
                sub(b"EPFD", zstr("Second perk text")),
                sub(b"EPFT", b"\x07"),
                sub(b"EPFD", zstr("")),
            ],
        )
    ]

    info_records = [
        record(
            b"INFO",
            own | 0x808,
            [
                sub(b"EDID", zstr("TestInfo")),
                sub(b"RNAM", zstr("Ask about the rumor.")),
                trdt(1),
                sub(b"NAM1", zstr("Have you heard of the Dragonborn?")),
                trdt(2),
                sub(b"NAM1", zstr("They say Whiterun is safe.")),
            ],
        )
    ]
    dial_records = [
        record(b"DIAL", own | 0x809, [sub(b"EDID", zstr("TestTopic")), sub(b"FULL", zstr("Rumors"))]),
        group(own | 0x809, 7, info_records),
    ]

    misc_groups = [
        top("WOOP", [record(b"WOOP", own | 0x80A, [sub(b"EDID", zstr("WordForce")), sub(b"FULL", zstr("Fus")), sub(b"TNAM", zstr("Force"))])]),
        top("MGEF", [record(b"MGEF", own | 0x80B, [sub(b"EDID", zstr("TestEffect")), sub(b"FULL", zstr("Test Effect")), sub(b"DNAM", zstr("A test magic effect."))])]),
        top("ACTI", [record(b"ACTI", own | 0x80C, [sub(b"EDID", zstr("TestActivator")), sub(b"FULL", zstr("Strange Stone")), sub(b"RNAM", zstr("Touch the stone"))])]),
        top("REGN", [
            record(b"REGN", own | 0x810, [sub(b"EDID", zstr("TestRegion")), sub(b"RDMP", zstr("The Testing Grounds"))]),
            # Two RDMP entries: DSD can only apply one replacement per region, generator keeps the first and warns.
            record(b"REGN", own | 0x811, [sub(b"EDID", zstr("MultiRegion")), sub(b"RDMP", zstr("First Area")), sub(b"RDMP", zstr("Second Area"))]),
        ]),
    ]

    # A DIAL record owned by master index 1 -> Update.esm.
    master_dial = [top("DIAL", [record(b"DIAL", 0x0100ABCD, [sub(b"EDID", zstr("UpdateTopic")), sub(b"FULL", zstr("Update Topic"))])])]

    children = [
        top("FLOR", flor_records),
        top("BOOK", book_records),
        top("NPC_", npc_records),
        top("GMST", gmst_records),
        top("MESG", msg_records),
        top("QUST", quest_records),
        top("PERK", perk_records),
        top("DIAL", dial_records),
        *misc_groups,
        *master_dial,
    ]
    return tes4(["Skyrim.esm", "Update.esm"]) + b"".join(children)


def make_light_plugin() -> bytes:
    records = [
        record(b"FLOR", 0x00000800, [sub(b"EDID", zstr("LightFlower")), sub(b"FULL", zstr("Light Flower")), sub(b"RNAM", zstr("Pick the light flower"))]),
        record(b"ACTI", 0x00000801, [sub(b"EDID", zstr("LightActivator")), sub(b"FULL", zstr("Light Stone")), sub(b"RNAM", zstr("Touch the light stone"))]),
    ]
    return tes4([], flags=0x200) + top("FLOR", records[:1]) + top("ACTI", records[1:])


def make_strings_files(records: list[tuple[int, str]]) -> bytes:
    payload = bytearray()
    directory = bytearray()
    for string_id, text in records:
        directory += struct.pack("<II", string_id, len(payload))
        payload += text.encode("utf-8") + b"\x00"
    return struct.pack("<I", len(records)) + bytes(directory) + bytes(payload)


def make_length_strings_files(records: list[tuple[int, str]]) -> bytes:
    payload = bytearray()
    directory = bytearray()
    for string_id, text in records:
        raw = text.encode("utf-8")
        directory += struct.pack("<II", string_id, len(payload))
        payload += struct.pack("<I", len(raw)) + raw
    return struct.pack("<I", len(records)) + bytes(directory) + bytes(payload)


def make_localized_plugin() -> tuple[bytes, bytes, bytes, bytes]:
    own = 0x01000000  # one master: Skyrim.esm
    plugin = tes4(["Skyrim.esm"], flags=0x80, description="Synthetic localized plugin") + b"".join([
        top("FLOR", [
            record(b"FLOR", own | 0x800, [sub(b"EDID", zstr("LocFlower")), sub(b"FULL", struct.pack("<I", 0x0A)), sub(b"RNAM", struct.pack("<I", 0x0C))]),
            # Missing string ID 0x99 -> field skipped, record still produces nothing.
            record(b"FLOR", own | 0x801, [sub(b"EDID", zstr("MissingString")), sub(b"FULL", struct.pack("<I", 0x99))]),
        ]),
        top("BOOK", [
            record(b"BOOK", own | 0x802, [sub(b"EDID", zstr("LocBook")), sub(b"FULL", struct.pack("<I", 0x0A)), sub(b"DESC", struct.pack("<I", 0x0B))]),
        ]),
        top("INFO", [
            record(b"INFO", own | 0x803, [sub(b"EDID", zstr("LocInfo")), trdt(3), sub(b"NAM1", struct.pack("<I", 0x0D))]),
        ]),
    ])
    strings = make_strings_files([(0x0A, "Localized Flower")])
    dlstrings = make_length_strings_files([(0x0B, "A localized description from DLSTRINGS.")])
    ilstrings = make_length_strings_files([(0x0C, "Pick the localized flower"), (0x0D, "Localized dialogue from ILSTRINGS.")])
    return plugin, strings, dlstrings, ilstrings


DEMO_TERMS: list[tuple[str, str]] = [
    ("Whiterun", "雪漫城"),
    ("Dragonborn", "龙裔"),
    ("Deathbell", "死亡丧钟"),
    ("Harvest Deathbell", "采集死亡丧钟"),
    ("The Book of Testing", "测试之书"),
    ("Testing Notes", "测试笔记"),
    ("Whiterun Guard", "雪漫城卫兵"),
    ("Ask about the rumor.", "询问传闻。"),
    ("Quest complete.", "任务完成。"),
    ("Force", "力量"),
    ("Skyrim", "天际"),
    ("Jarl Balgruuf the Greater", "领主巴尔古夫"),
    ("Balgruuf", "巴尔古夫"),
    ("Choose this path.", "选择这条道路。"),
    ("Test Perk", "测试专长"),
    ("Fus", "Fus（伏斯）"),
]


def make_sst(terms: list[tuple[str, str]], version: int = 8) -> bytes:
    magic = b"SSU" + str(version + 1).encode("ascii")
    out = bytearray(magic)
    if version > 3:
        out += b"\x00"
    if version > 7:
        out += struct.pack("<i", 0)
    if version > 6:
        out += struct.pack("<i", 0)
    for i, (source, target) in enumerate(terms):
        out += b"\x00"  # list index
        out += struct.pack("<i", i + 1)
        out += struct.pack("<I", 0x02000800 + i)
        if version > 4:
            out += b"FLOR"
        out += b"FULL"
        if version > 2:
            out += struct.pack("<H", 0)
        if version > 3:
            out += struct.pack("<HI", 0, 0)
        if version > 5:
            out += b"\x00"
        out += bytes([0x01])  # translated
        for value in (source, target):
            raw = value.encode("utf-16le")
            out += struct.pack("<i", len(raw)) + raw
    return bytes(out)


def make_eet(terms: list[tuple[str, str]], version: int = 3) -> bytes:
    def s4(value: str) -> bytes:
        raw = value.encode("utf-8")
        return struct.pack("<I", len(raw)) + raw

    def s2(value: str) -> bytes:
        raw = value.encode("utf-8")
        return struct.pack("<H", len(raw)) + raw

    out = bytearray(b"EET_" + struct.pack("<i", 2) + struct.pack("<I", version) + b"GAME" + s2("SE") + b"LINE" + struct.pack("<I", len(terms)))
    for i, (source, target) in enumerate(terms):
        payload = bytearray()
        for value in ("FLOR", f"{0x02000800 + i:08X}", "DeathBell01", "FULL", source, target, ""):
            payload += s4(value)
        payload += struct.pack("<i", 0)          # index
        payload += struct.pack("<h", 0)          # status
        payload += struct.pack("<i", i + 1)      # text id
        payload += s4("")                         # comment
        payload += struct.pack("<I", 0)          # original hash
        payload += s4("")                         # normalized original
        payload += struct.pack("<I", 0)          # normalized hash
        payload += struct.pack("<I", 0)          # original number cache
        payload += struct.pack("<I", 0)          # translation number cache
        payload += struct.pack("<i", -1)         # icon
        out += struct.pack("<I", len(payload)) + payload
    return bytes(out)


def make_eet_xml(terms: list[tuple[str, str]]) -> str:
    rows = []
    for i, (source, target) in enumerate(terms):
        esc_s = source.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
        esc_t = target.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
        rows.append(
            f"  <ESP><GRUP>FLOR</GRUP><ID>{0x02000800 + i:08X}</ID><EDID>DeathBell01</EDID><CHAMP>FULL</CHAMP>"
            f"<ORIGINAL>{esc_s}</ORIGINAL><TRADUIT>{esc_t}</TRADUIT><PERSO></PERSO><INDEX>0</INDEX><STATUS>0</STATUS></ESP>"
        )
    return '<?xml version="1.0" encoding="utf-8"?>\n<DocumentElement>\n' + "\n".join(rows) + "\n</DocumentElement>\n"


def write_samples() -> None:
    SAMPLES.mkdir(parents=True, exist_ok=True)
    (SAMPLES / "DemoQuest.esp").write_bytes(make_demo_plugin())
    (SAMPLES / "LightSample.esl").write_bytes(make_light_plugin())
    loc_dir = SAMPLES / "LocalizedSample" / "Strings"
    loc_dir.mkdir(parents=True, exist_ok=True)
    plugin, strings, dlstrings, ilstrings = make_localized_plugin()
    (SAMPLES / "LocalizedSample" / "LocalizedSample.esp").write_bytes(plugin)
    (loc_dir / "LocalizedSample_english.strings").write_bytes(strings)
    (loc_dir / "LocalizedSample_english.dlstrings").write_bytes(dlstrings)
    (loc_dir / "LocalizedSample_english.ilstrings").write_bytes(ilstrings)

    dict_dir = SAMPLES / "dictionaries"
    dict_dir.mkdir(parents=True, exist_ok=True)
    header = "original\ttranslation\n"
    (dict_dir / "WithLight_demo.tsv").write_text(header + "\n".join(f"{s}\t{t}" for s, t in DEMO_TERMS) + "\n", encoding="utf-8-sig")
    (dict_dir / "WithLight_demo.sst").write_bytes(make_sst(DEMO_TERMS))
    (dict_dir / "WithLight_demo.eet").write_bytes(make_eet(DEMO_TERMS))
    (dict_dir / "WithLight_demo.xml").write_text(make_eet_xml(DEMO_TERMS), encoding="utf-8")
    # A smaller overlapping dictionary, useful for testing priority and conflicts.
    extra = [("Whiterun", "白漫城"), ("Riverwood", "溪木镇"), ("Dragonborn", "龙裔")]
    (dict_dir / "Extra_demo.tsv").write_text(header + "\n".join(f"{s}\t{t}" for s, t in extra) + "\n", encoding="utf-8")
    (dict_dir / "Extra_demo.json").write_text(
        '{"Whiterun":"白漫城","Riverwood":"溪木镇","Dragonborn":"龙裔"}\n', encoding="utf-8"
    )


if __name__ == "__main__":
    write_samples()
    print(f"Samples written to {SAMPLES}")
