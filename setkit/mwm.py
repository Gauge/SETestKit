"""What a model file (.mwm) names outside and inside itself, read as the game reads it (VRageRender.Import.MyModelImporter)."""
import struct

TEXTURES = ('ColorMetalTexture', 'NormalGlossTexture', 'AddMapsTexture', 'AlphamaskTexture')   # the ones the game draws


class Reader:
    def __init__(self, f):
        self.f = f

    def take(self, size):
        data = self.f.read(size)
        if len(data) < size:
            raise ValueError('it ends too early')
        return data

    def int(self):
        return struct.unpack('<i', self.take(4))[0]

    def text(self):
        size = shift = 0
        while True:
            byte = self.take(1)[0]
            size |= (byte & 0x7F) << shift
            if byte < 0x80:
                return self.take(size).decode('utf-8', 'replace')
            shift += 7

    def pairs(self):
        return {self.text(): self.text() for _ in range(self.int())}

    def skip(self, size):
        self.f.seek(size, 1)


class Model:
    """lods: their models. textures: {path: material}. dummies: {name: custom data}. sections: names."""

    def __init__(self, path):
        self.lods, self.textures, self.dummies, self.sections = [], {}, {}, set()
        with open(path, 'rb') as f:
            r = Reader(f)
            r.text()
            head = [r.text() for _ in range(r.int())]
            self.version = int(head[0].replace('Version:', '')) if head and 'Version:' in head[0] else 0
            self.old = self.version < 1066002       # no index: an older layout, which is not read here
            if self.old:
                return
            index = {}
            for _ in range(r.int()):
                name = r.text()
                index[name] = r.int()
            for name, read in (('LODs', self.read_lods), ('MeshParts', self.read_parts), ('Dummies', self.read_dummies), ('Sections', self.read_sections)):
                if name in index:
                    f.seek(index[name])
                    r.text()
                    read(r)

    def read_lods(self, r):
        for _ in range(r.int()):
            r.skip(4)
            model = r.text()
            r.text()
            if model:
                self.lods.append(model if '.mwm' in model else model + '.mwm')

    def read_parts(self, r):
        for _ in range(r.int()):
            r.skip(4)
            r.skip(4 * r.int())
            if not r.take(1)[0]:
                continue
            material = r.text()
            textures = r.pairs()
            if self.version >= 1068001:
                r.pairs()
            if self.version < 1157001:
                r.skip(28)
            if r.text() == 'GLASS':
                r.text(), r.text(), r.skip(1)
                continue        # drawn by its transparent material, not by these textures
            for kind in TEXTURES:
                if textures.get(kind):
                    self.textures.setdefault(textures[kind], material)

    def read_dummies(self, r):
        for _ in range(r.int()):
            name = r.text()
            r.skip(64)
            self.dummies[name] = r.pairs()

    def read_sections(self, r):
        for _ in range(r.int()):
            self.sections.add(r.text())
            for _ in range(r.int()):
                r.text()
                r.skip(8)
