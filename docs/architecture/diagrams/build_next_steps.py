"""Render docs/solution-overview/next-steps-sandbox.md to PDF with the same styling as the architecture document."""
import html, pathlib, re
from reportlab.lib.pagesizes import A4
from reportlab.lib import colors
from reportlab.lib.units import mm
from reportlab.lib.styles import getSampleStyleSheet, ParagraphStyle
from reportlab.platypus import SimpleDocTemplate, Paragraph, Spacer, ListFlowable, ListItem

SRC = pathlib.Path(__file__).parent.parent.parent / "solution-overview" / "next-steps-sandbox.md"
OUT = SRC.with_suffix(".pdf")
INK, INK2 = "#15233B", "#3C4858"
ss = getSampleStyleSheet()
H1 = ParagraphStyle("h1", parent=ss["Title"], fontSize=17, leading=21, textColor=INK, alignment=0, spaceAfter=6)
H2 = ParagraphStyle("h2", parent=ss["Heading2"], fontSize=12.5, leading=16, textColor=INK, spaceBefore=12, spaceAfter=4)
B = ParagraphStyle("b", parent=ss["BodyText"], fontSize=9.6, leading=13.5, textColor=INK, spaceAfter=5)
LI = ParagraphStyle("li", parent=B, spaceAfter=3)

def inline(t):
    t = html.escape(t)
    t = re.sub(r"\*\*(.+?)\*\*", r"<b>\1</b>", t)
    t = re.sub(r"`(.+?)`", r"<font face='Courier' size='8.6'>\1</font>", t)
    return t

story, items, numbered = [], [], False
def flush():
    global items
    if items:
        story.append(ListFlowable([ListItem(Paragraph(inline(i), LI), leftIndent=12) for i in items],
                                  bulletType="1" if numbered else "bullet", start="1" if numbered else "•", bulletFontSize=8, leftIndent=14))
        items = []
for line in SRC.read_text().splitlines():
    if line.startswith("# "): flush(); story.append(Paragraph(inline(line[2:]), H1))
    elif line.startswith("## "): flush(); story.append(Paragraph(inline(line[3:]), H2))
    elif re.match(r"^- ", line):
        if items and numbered: flush()
        numbered = False; items.append(line[2:])
    elif re.match(r"^\d+\. ", line):
        if items and not numbered: flush()
        numbered = True; items.append(re.sub(r"^\d+\. ", "", line))
    elif line.strip() == "": flush()
    else: flush(); story.append(Paragraph(inline(line), B))
flush()

def footer(c, d):
    c.saveState(); c.setFont("Helvetica", 7.5); c.setFillColor(colors.HexColor(INK2))
    c.drawString(18*mm, 10*mm, "Loss Run Intelligence · proof of concept · synthetic data only"); c.drawRightString(A4[0]-18*mm, 10*mm, f"{d.page}"); c.restoreState()
SimpleDocTemplate(str(OUT), pagesize=A4, leftMargin=20*mm, rightMargin=20*mm, topMargin=18*mm, bottomMargin=18*mm,
                  title="Next steps in the organisation's Azure sandbox").build(story, onFirstPage=footer, onLaterPages=footer)
print("ok", OUT)
