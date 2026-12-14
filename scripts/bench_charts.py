"""Shared SVG drawing primitives for the import and query benchmarks."""
import math
import xml.etree.ElementTree as ET


MINT, GOLD = "#53e5c1", "#ffba76"
WHITE, MUTED, GRID = "#f4f8ff", "#adc1d9", "#2a4059"


class Chart:
    def __init__(self, height, title, subtitle, description):
        self.svg = ET.Element("svg", xmlns="http://www.w3.org/2000/svg", width="1060",
                              height=str(height), viewBox=f"0 0 1060 {height}", role="img",
                              **{"aria-labelledby": "title desc", "font-family": "Inter, Arial, sans-serif"})
        ET.SubElement(self.svg, "title", id="title").text = title
        ET.SubElement(self.svg, "desc", id="desc").text = description
        bg = ET.SubElement(ET.SubElement(self.svg, "defs"), "linearGradient", id="bg", x2="1", y2="1")
        for offset, color in (("0", "#132741"), ("1", "#091523")):
            ET.SubElement(bg, "stop", offset=offset, **{"stop-color": color})
        self.rect(0, 0, 1060, height, "url(#bg)", 20)
        self.text(36, 50, title, 30, WHITE, 700)
        self.text(36, 81, subtitle, 17)
        self.line(36, 105, 1024, 105)

    def rect(self, x, y, width, height, color, radius):
        ET.SubElement(self.svg, "rect", x=f"{x:g}", y=f"{y:g}", width=f"{width:.2f}",
                      height=str(height), rx=str(radius), fill=color)

    def text(self, x, y, value, size=16, color=MUTED, weight=400, anchor="start"):
        ET.SubElement(self.svg, "text", x=f"{x:g}", y=f"{y:g}", fill=color,
                      **{"font-size": str(size), "font-weight": str(weight), "text-anchor": anchor}).text = str(value)

    def line(self, x1, y1, x2, y2):
        ET.SubElement(self.svg, "line", x1=str(x1), x2=str(x2), y1=str(y1), y2=str(y2), stroke=GRID)

    def point(self, x, y, color):
        if color == MINT:
            ET.SubElement(self.svg, "circle", cx=f"{x:.2f}", cy=f"{y:.2f}", r="5", fill=color)
        else:
            self.rect(x - 4.5, y - 4.5, 9, 9, color, 1)

    def render(self):
        ET.indent(self.svg)
        return ET.tostring(self.svg, encoding="unicode") + "\n"


def scale(maximum):
    """Round up to a readable axis limit, keeping the baseline at zero."""
    unit = 10 ** math.floor(math.log10(maximum))
    return next(tick * unit for tick in (1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10) if tick * unit >= maximum)
