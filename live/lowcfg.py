#!/usr/bin/env python3
"""Ultra-low graphics for harness runs, and the player's own settings back afterwards.

  lowcfg.py apply   <SpaceEngineers.cfg> <backup> <width> <height> <fps>
  lowcfg.py restore <SpaceEngineers.cfg> <backup>

apply keeps the player's file as <backup> (only if no backup exists yet, so a run that died before
restoring never overwrites the real settings with low ones), then sets the lowest value of every
render setting. restore puts <backup> back and removes it. Enum values are the game's own
(VRageRender.MyShadowsQuality, MyTextureQuality, MyRenderQualityEnum, MyTextureAnisoFiltering,
MyAntialiasingMode in VRage.Render.dll).
"""
import os
import re
import shutil
import sys

LOW = {
    'WindowMode': '1',                 # FullscreenWindow: fills gamescope's small nested screen
    'VerticalSync': '1',               # caps rendering at gamescope's nested refresh (-r)
    'PostProcessingEnabled': 'False',
    'FlaresIntensity': '0',
    'TreeViewDistance': '0',
    'GrassDensity': '0',
    'GrassDrawDistance': '0',
    'AntialiasingMode': '0',           # NONE
    'ShadowMapResolution': '3',        # DISABLED
    'AmbientOcclusionEnabled': 'False',
    'TextureQuality': '0',             # LOW
    'VoxelTextureQuality': '0',        # LOW
    'AnisotropicFiltering': '0',       # NONE
    'ModelQuality': '0',               # LOW
    'VoxelQuality': '0',               # LOW
    'ShaderQuality': '0',              # LOW
    'LightsQuality': '0',              # LOW
    'EnableDynamicMusic': 'False',
}


def set_value(text, key, value):
    pattern = re.compile(r'(<Key>%s</Key>\s*<Value>\s*<Value xsi:type="[^"]+">)[^<]*(</Value>)' % re.escape(key))
    text, n = pattern.subn(lambda m: m.group(1) + value + m.group(2), text, count=1)
    return text, n


def apply(cfg, backup, width, height, fps):
    if not os.path.exists(backup):
        shutil.copy2(cfg, backup)
    text = open(cfg, encoding='utf-8-sig', newline='').read()  # keep the file's CRLF
    values = dict(LOW, ScreenWidth=width, ScreenHeight=height, RefreshRate=str(int(fps) * 1000))
    missing = []
    for key, value in values.items():
        text, n = set_value(text, key, value)
        if not n:
            missing.append(key)
    open(cfg, 'w', encoding='utf-8-sig', newline='').write(text)
    print('low settings: %sx%s @ %s fps%s' % (width, height, fps, ('; not in cfg: ' + ','.join(missing)) if missing else ''))


def restore(cfg, backup):
    if os.path.exists(backup):
        shutil.copy2(backup, cfg)
        os.remove(backup)
        print('player settings restored')


def main():
    if len(sys.argv) == 7 and sys.argv[1] == 'apply':
        apply(*sys.argv[2:])
    elif len(sys.argv) == 4 and sys.argv[1] == 'restore':
        restore(*sys.argv[2:])
    else:
        sys.exit(__doc__)


if __name__ == '__main__':
    main()
