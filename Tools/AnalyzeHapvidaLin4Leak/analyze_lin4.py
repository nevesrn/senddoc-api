#!/usr/bin/env python3
"""Analyze Hapvida bulk TXT for line-4 (tipo 4) record boundary issues (SEPACAO split)."""
import re
import sys
from pathlib import Path

# VB: Ft.DetectHapvidaInputEncoding - simplified: try cp1252, fallback utf-8-sig
def open_hapvida(path: Path):
    raw = path.read_bytes()[:4]
    enc = "cp1252"
    if raw.startswith(b"\xef\xbb\xbf"):
        enc = "utf-8-sig"
    return path.open("r", encoding=enc, errors="replace")


def mid(s: str, start_1based: int, length: int) -> str:
    i = start_1based - 1
    return s[i : i + length] if i < len(s) else ""


def valid_email(s: str) -> bool:
    s = s.strip()
    return bool(s and re.match(r"^[^@\s]+@[^@\s]+\.[^@\s]+$", s, re.I))


def analyze(path: str, max_report: int = 50):
    path = Path(path)
    print(f"File: {path}")
    print(f"Size: {path.stat().st_size:,} bytes ({path.stat().st_size / 1024 / 1024:.1f} MB)")
    print()

    # Current record (between tipo 2 boundaries)
    rec_line2 = 0
    rec_name = ""
    rec_obrig = ""
    rec_email = ""
    rec_saida_email = False
    rec_lin4: list[tuple[int, str, str]] = []  # (line_no, codLin4, preview)

    # Previous record (for flush simulation at new tipo 2)
    prev_obrig = ""
    prev_name = ""
    prev_line2 = 0
    prev_lin4: list[tuple[int, str, str]] = []
    prev_saida = False

    pri_imp = False
    total_lines = 0
    total_rec = 0
    rec_with_lin4 = 0
    rec_without_lin4 = 0

    # Anomalies
    mismatch_in_record: list[dict] = []  # lin4 cod != obrigacao same record
    orphan_lin4_cod: list[dict] = []  # lin4 cod matches PREVIOUS obrig at flush (late line 4?)
    flush_would_attach: list[dict] = []  # at tipo 2, prev had lin4 that would go to prev file
    missing_t2_gaps: list[dict] = []  # tipo 4 before any tipo 2 in file (shouldn't happen)
    empty_lin4_filtered: list[dict] = []  # VB filters empty tipo 4 (tipo 03 + zeros)

    stats_lin4_per_rec: list[int] = []

    with open_hapvida(path) as f:
        for line_no, raw in enumerate(f, 1):
            total_lines += 1
            line = raw.rstrip("\r\n")
            if not line:
                continue
            teste = line[0]

            if teste == "2":
                # SEPACAO: flush previous record's dtdadosLin4 into previous monta
                if pri_imp and prev_lin4:
                    flush_would_attach.append(
                        {
                            "flush_at_line": line_no,
                            "prev_line2": prev_line2,
                            "prev_name": prev_name[:40],
                            "prev_obrig": prev_obrig,
                            "prev_saida_email": prev_saida,
                            "lin4_count": len(prev_lin4),
                            "lin4_cods": [x[1] for x in prev_lin4[:5]],
                        }
                    )
                    for ln, cod, _ in prev_lin4:
                        if prev_obrig and cod.strip() and cod.strip() != prev_obrig.strip():
                            if cod.strip()[:10] == prev_obrig.strip()[:10]:
                                pass  # partial ok
                            else:
                                orphan_lin4_cod.append(
                                    {
                                        "line": ln,
                                        "codLin4": cod,
                                        "expected_obrig": prev_obrig,
                                        "prev_name": prev_name[:40],
                                        "flush_at": line_no,
                                    }
                                )

                stats_lin4_per_rec.append(len(rec_lin4))
                if rec_lin4:
                    rec_with_lin4 += 1
                elif pri_imp:
                    rec_without_lin4 += 1

                # rotate: current becomes previous, start new
                prev_obrig = rec_obrig
                prev_name = rec_name
                prev_line2 = rec_line2
                prev_lin4 = rec_lin4
                prev_saida = rec_saida_email

                total_rec += 1
                rec_line2 = line_no
                rec_name = mid(line, 69, 36).strip() if len(line) >= 69 else ""
                rec_obrig = ""
                rec_email = ""
                rec_saida_email = False
                rec_lin4 = []
                pri_imp = True

            elif teste == "1" and pri_imp:
                # VB Case "1" - obrigacao Mid 63,15 email 3,60
                email = re.sub(r"\s", "", mid(line, 3, 60).strip())
                rec_obrig = mid(line, 63, 15).strip()
                rec_email = email
                rec_saida_email = bool(email and valid_email(email))

            elif teste == "4" and pri_imp:
                cod = mid(line, 2, 14)
                # VB filter: tipo 03 odonto zeros
                txt_filtered = line
                if mid(line, 155, 2) == "03":
                    if mid(line, 235, 8) == "00001000" and mid(line, 125, 10) == "0000000000":
                        empty_lin4_filtered.append({"line": line_no, "cod": cod, "obrig": rec_obrig})
                        txt_filtered = ""

                if txt_filtered:
                    rec_lin4.append((line_no, cod, line[:80]))
                    if rec_obrig and cod.strip() and cod.strip() != rec_obrig.strip():
                        mismatch_in_record.append(
                            {
                                "line": line_no,
                                "codLin4": cod,
                                "obrigacao": rec_obrig,
                                "name": rec_name[:40],
                                "rec_line2": rec_line2,
                            }
                        )

            if line_no % 2_000_000 == 0:
                print(f"  ... {line_no:,} lines, {total_rec:,} records", flush=True)

    # EOF flush (last record)
    if rec_lin4:
        stats_lin4_per_rec.append(len(rec_lin4))
        rec_with_lin4 += 1
    elif pri_imp:
        rec_without_lin4 += 1

    print("=== RESUMO ===")
    print(f"Total linhas: {total_lines:,}")
    print(f"Total registros (tipo 2): {total_rec:,}")
    print(f"Com linha 4: {rec_with_lin4:,} | Sem linha 4: {rec_without_lin4:,}")
    if stats_lin4_per_rec:
        print(f"Linhas 4 por registro: min={min(stats_lin4_per_rec)} max={max(stats_lin4_per_rec)} avg={sum(stats_lin4_per_rec)/len(stats_lin4_per_rec):.2f}")
    print(f"Linha 4 filtrada (VB empty): {len(empty_lin4_filtered):,}")
    print(f"codLin4 != obrigacao (mesmo registro): {len(mismatch_in_record):,}")
    print(f"codLin4 != obrig prev no flush: {len(orphan_lin4_cod):,}")
    print()

    def show(title, items, keys):
        print(f"=== {title} (top {min(max_report, len(items))}) ===")
        for it in items[:max_report]:
            print("  " + " | ".join(f"{k}={it[k]}" for k in keys))
        print()

    show("codLin4 diverge da obrigacao no MESMO registro", mismatch_in_record, 
         ["line", "rec_line2", "name", "obrigacao", "codLin4"])
    show("codLin4 no flush nao bate obrigacao anterior", orphan_lin4_cod,
         ["line", "flush_at", "prev_name", "expected_obrig", "codLin4"])

    # Pattern: record WITHOUT lin4 followed by record WITH lin4 - check if next record's first lin4 cod matches prev obrig
    print("=== Scan: linha 4 do registro anterior aparece no INICIO do proximo (ordem no arquivo) ===")
    cross_leak_candidates = []
    with open_hapvida(path) as f:
        prev_o = ""
        prev_n = ""
        prev_l2 = 0
        prev_had4 = False
        in_rec = False
        seen_1 = False
        first_4_after_2 = None
        for line_no, raw in enumerate(f, 1):
            line = raw.rstrip("\r\n")
            if not line:
                continue
            t = line[0]
            if t == "2":
                if in_rec and not prev_had4 and first_4_after_2 and prev_o:
                    cod, fl = first_4_after_2
                    if cod.strip() == prev_o.strip():
                        cross_leak_candidates.append({
                            "line4": fl, "cod": cod, "prev_obrig": prev_o, "prev_name": prev_n[:30],
                            "prev_line2": prev_l2, "next_line2": line_no
                        })
                prev_o = mid(line, 63, 15).strip()  # wrong - obrig on line 1 not 2
                prev_n = mid(line, 69, 36).strip()
                prev_l2 = line_no
                prev_had4 = False
                in_rec = True
                seen_1 = False
                first_4_after_2 = None
                rec_o = ""
            elif t == "1" and in_rec:
                seen_1 = True
                rec_o = mid(line, 63, 15).strip()
                prev_o = rec_o  # update after line 1
            elif t == "4" and in_rec:
                prev_had4 = True
                if first_4_after_2 is None:
                    first_4_after_2 = (mid(line, 2, 14), line_no)

    show("Primeira linha4 do registro B usa cod da obrigacao A (candidato vazamento)", cross_leak_candidates,
         ["prev_line2", "next_line2", "prev_name", "prev_obrig", "cod", "line4"])

    return 0


if __name__ == "__main__":
    p = sys.argv[1] if len(sys.argv) > 1 else r"c:\ENTRADA\PRODUCAO\06 2026\TESTES HAPVIDA\H.FI.BI.CO.5838874_COP_V10.07_EMAIL.TXT"
    sys.exit(analyze(p))
