"""python -I tools/make_icon.py: draws release/icon.png (256x256): a sleeping monster (closed eyes, three Zs) in a frame.
Our own art, no game assets."""
import os
from PIL import Image, ImageDraw

R = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
S = 4 * 256
img = Image.new("RGB", (S, S), (8, 10, 12))
d = ImageDraw.Draw(img)
O, DIM, LIGHT = (255, 106, 0), (110, 46, 0), (255, 170, 60)
W = S // 50
# frame
d.rectangle([int(S * .12), int(S * .14), int(S * .88), int(S * .86)], outline=O, width=W)
# the monster: a dim dome with two horns, sitting on the frame's floor
x0, x1, top, base = S * .20, S * .66, S * .40, S * .78
d.pieslice([x0, top, x1, top + (x1 - x0)], 180, 360, fill=DIM)
d.rectangle([x0, top + (x1 - x0) / 2 - 1, x1, base], fill=DIM)
d.polygon([(x0 + S * .03, top + S * .10), (x0 + S * .01, top - S * .06), (x0 + S * .13, top + S * .03)], fill=DIM)
d.polygon([(x1 - S * .03, top + S * .10), (x1 - S * .01, top - S * .06), (x1 - S * .13, top + S * .03)], fill=DIM)
# closed eyes
for cx in (S * .33, S * .53):
    d.arc([cx - S * .06, S * .52, cx + S * .06, S * .62], 0, 180, fill=O, width=W)
# three Zs, growing
def zed(x, y, s, col):
    d.line([(x, y), (x + s, y), (x, y + s), (x + s, y + s)], fill=col, width=max(W * 2 // 3, 1), joint="curve")
zed(S * .60, S * .36, S * .05, O)
zed(S * .67, S * .27, S * .07, O)
zed(S * .75, S * .19, S * .08, LIGHT)
img = img.resize((256, 256), Image.LANCZOS)
img.save(os.path.join(R, "release", "icon.png"))
print("icon written")
