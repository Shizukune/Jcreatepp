import * as Blockly from 'blockly/core';

type Bounds = { left: number; top: number; right: number; bottom: number };

/** Test the leading part of the dragged header, so a tall body can extend beyond the mouth. */
export function headerInMouth(header: Bounds, mouth: Bounds): boolean {
  const width = Math.min(22, header.right - header.left);
  const fullHeight = header.bottom - header.top;
  const height = Math.min(18, fullHeight);
  if (width <= 0 || height <= 0) return false;
  const top = header.top + (fullHeight - height) / 2;
  const x = header.left + width / 2;
  const y = top + height / 2;
  if (x <= mouth.left + 2 || x >= mouth.right - 2 || y <= mouth.top + 2 || y >= mouth.bottom - 2) return false;
  const w = Math.min(header.left + width, mouth.right) - Math.max(header.left, mouth.left);
  const h = Math.min(top + height, mouth.bottom) - Math.max(top, mouth.top);
  return w * h >= width * height * 0.6;
}

// Jcreate++ event hats have exactly a header, a DO row and a footer. Use the
// rendered DO connector for the inner corner, and exclude the bottom bar.
function mouthOf(block: Blockly.BlockSvg): Bounds | null {
  const connection = block.getInput('DO')?.connection as Blockly.RenderedConnection | undefined;
  if (!connection) return null;
  const offset = connection.getOffsetInBlock();
  const box = block.getBoundingRectangle();
  const at = block.getRelativeToSurfaceXY();
  const footer = block.workspace.getRenderer().getConstants().BOTTOM_ROW_AFTER_STATEMENT_MIN_HEIGHT;
  return { left: at.x + offset.x, top: at.y + offset.y, right: box.right, bottom: box.bottom - footer };
}

export function overlappedClickEvent(ws: Blockly.WorkspaceSvg, id: string, drop: { x: number; y: number }): string | null {
  const source = ws.getBlockById(id);
  if (!source || source.type !== 'jcreatepp_on_update' || source.getParent() ||
      !source.isEnabled() || source.isCollapsed()) return null;
  const connection = source.getInput('DO')?.connection as Blockly.RenderedConnection | undefined;
  if (!connection) return null;
  const sourceBox = source.getBoundingRectangle();
  const header = {
    left: drop.x, top: drop.y, right: drop.x + sourceBox.right - sourceBox.left,
    bottom: drop.y + connection.getOffsetInBlock().y,
  };
  const hits = ws.getTopBlocks(false).filter(block => {
    if (block.type !== 'jcreatepp_on_interact' || !block.isEnabled() || block.isCollapsed()) return false;
    const mouth = mouthOf(block);
    return mouth != null && headerInMouth(header, mouth);
  });
  return hits.length === 1 ? hits[0].id : null;
}
