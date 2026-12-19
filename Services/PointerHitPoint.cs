namespace AutoWeaver.Services;

/// <summary>Choose a real painted fragment, not blank space in a wrapped element's union rectangle.</summary>
internal static class PointerHitPoint
{
    internal const string Choose = """
    (e, aim) => {
      const box = e.getBoundingClientRect(), style = getComputedStyle(e);
      const bx = parseFloat(style.borderLeftWidth) || 0, by = parseFloat(style.borderTopWidth) || 0;
      const hit = (x,y) => {
        let el = document.elementFromPoint(x,y);
        while (el?.shadowRoot) { const child = el.shadowRoot.elementFromPoint(x,y); if (!child || child === el) break; el = child; }
        for (let node=el;node;node=node.parentElement || node.getRootNode()?.host) if (node === e) return true;
        return false;
      };
      // A hover can reflow text or shrink a button between the move and the press.
      // Keep the original padding-relative point only if it still hits this target.
      if (aim.length === 4) {
        const x = box.left + bx + aim[2], y = box.top + by + aim[3];
        if (x >= box.left && x < box.right && y >= box.top && y < box.bottom && hit(x,y))
          return [x-box.left,y-box.top,aim[2],aim[3]];
      }
      const rects = Array.from(e.getClientRects()).slice(0,160);
      if (rects.length <= 1) rects.unshift(box);
      for (const rect of rects) {
        const left=Math.max(1,rect.left), right=Math.min(innerWidth-1,rect.right);
        const top=Math.max(1,rect.top), bottom=Math.min(innerHeight-1,rect.bottom);
        if(right<=left || bottom<=top) continue;
        const points = [[left+(right-left)*aim[0],top+(bottom-top)*aim[1]],[(left+right)/2,(top+bottom)/2]];
        for(const [x,y] of points) if(hit(x,y)) return [x-box.left,y-box.top,x-box.left-bx,y-box.top-by];
      }
      return null; // Let the browser's ordinary actionability checks wait; never force through a cover.
    }
    """;
}
