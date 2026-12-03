"""Ultra-low graphics for harness runs, and the player's own settings back afterwards.

apply keeps the player's file as the backup (only if no backup exists yet, so a run that died before
restoring never overwrites the real settings with low ones), then sets the lowest value of every
render setting. restore puts the backup back and removes it. Enum values are the game's own
(VRageRender.MyShadowsQuality, MyTextureQuality, MyRenderQualityEnum, MyTextureAnisoFiltering,
MyAntialiasingMode in VRage.Render.dll).
"""
import os
import re
import shutil

LOW = {
    'VerticalSync': '1',               # caps rendering at the screen's refresh (on Linux, LIVE_FPS)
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


def apply(cfg, backup, values):
    """Sets LOW plus the driver's own values; returns the keys this cfg does not have."""
    if not os.path.exists(backup):
        shutil.copy2(cfg, backup)
    with open(cfg, encoding='utf-8-sig', newline='') as f:  # keep the file's CRLF
        text = f.read()
    missing = []
    for key, value in dict(LOW, **values).items():
        text, n = set_value(text, key, str(value))
        if not n:
            missing.append(key)
    with open(cfg, 'w', encoding='utf-8-sig', newline='') as f:
        f.write(text)
    return missing


def restore(cfg, backup):
    if os.path.exists(backup):
        shutil.copy2(backup, cfg)
        os.remove(backup)
