"""setk version    print the kit's version."""
from .common import Fail

VERSION = '1.0.0'


def main(argv):
    if argv:
        raise Fail(__doc__)
    print(VERSION)
    return 0
