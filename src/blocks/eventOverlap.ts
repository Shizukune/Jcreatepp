import * as Blockly from 'blockly/core';
import { isMotionTrigger } from './motionRepair';

type Bounds = { left: number; top: number; right: number; bottom: number };

/** Use the leading part of the header, with tolerance around the statement mouth. */
export function headerInMouth(header: Bounds, mouth: Bounds): boolean {
  const leadRight = Math.min(header.right, header.left + 72);
  const width = Math.min(leadRight, mouth.right) - Math.max(header.left, mouth.left);
  const height = Math.min(header.bottom, mouth.bottom) - Math.max(header.top, mouth.top);
  if (width < 6 || height < 4) return false;
  const tolerance = 4;
  const paddedWidth = Math.min(leadRight, mouth.right + tolerance) - Math.max(header.left, mouth.left - tolerance);
  const paddedHeight = Math.min(header.bottom, mouth.bottom + tolerance) - Math.max(header.top, mouth.top - tolerance);
  return paddedWidth * paddedHeight >= 64;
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
    if (!isMotionTrigger(block.type) || !block.isEnabled() || block.isCollapsed()) return false;
    const mouth = mouthOf(block);
    return mouth != null && headerInMouth(header, mouth);
  });
  return hits.length === 1 ? hits[0].id : null;
}

/** Use the final renderer bounds, including the newly added flag and condition. */
export function placeRepairedFrame(ws: Blockly.WorkspaceSvg, guardId: string, droppedId: string, clickId: string): void {
  const frame = ws.getBlockById(guardId)?.getRootBlock();
  if (!frame || frame.type !== 'jcreatepp_on_update') return;
  Blockly.renderManagement.triggerQueuedRenders(ws);
  const bounds = frame.getBoundingRectangle();
  const inRow = ws.getTopBlocks(false).filter(block => block !== frame).map(block => block.getBoundingRectangle())
    .filter(b => b.top < bounds.bottom && b.bottom > bounds.top).sort((a, b) => a.left - b.left);
  const gap = 24;
  const click = ws.getBlockById(clickId);
  const independent = frame.id === droppedId;
  if (!independent && !inRow.some(b => b.left < bounds.right && b.right > bounds.left)) return;
  let left = independent && click ? click.getBoundingRectangle().right + gap : bounds.left;
  const width = bounds.right - bounds.left;
  for (const block of inRow) {
    if (left + width + gap <= block.left) break;
    if (left < block.right + gap) left = block.right + gap;
  }
  frame.moveBy(left - bounds.left, 0);
}
