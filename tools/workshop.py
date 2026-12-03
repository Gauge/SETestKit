#!/usr/bin/env python3
"""setk workshop <id> [--full]: a Steam Workshop item's title, tags, dependencies and description.

Uses Steam's public GetPublishedFileDetails API, which needs no key and is not rate limited the way
the community pages are. Sends only the item id. --full prints the whole description.
"""
import json
import re
import sys
import urllib.parse
import urllib.request

API = 'https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/'


def details(item):
    data = urllib.parse.urlencode({'itemcount': 1, 'publishedfileids[0]': item}).encode()
    req = urllib.request.Request(API, data=data, headers={'User-Agent': 'setk'})
    with urllib.request.urlopen(req, timeout=20) as r:
        return json.load(r)['response']['publishedfiledetails'][0]


def plain(bbcode):
    text = re.sub(r'\[url=([^\]]+)\](.*?)\[/url\]', r'\2 (\1)', bbcode, flags=re.S)
    text = re.sub(r'\[\*\]', '  * ', text)
    return re.sub(r'\[/?[a-z0-9]+(=[^\]]*)?\]', '', text)


def main():
    args = [a for a in sys.argv[1:] if not a.startswith('--')]
    if len(args) != 1 or not args[0].isdigit():
        sys.exit(__doc__)
    d = details(args[0])
    if d.get('result') != 1:
        sys.exit('no such public item: %s (result %s)' % (args[0], d.get('result')))
    print(d.get('title', ''))
    print('tags:', ', '.join(t['tag'] for t in d.get('tags', [])))
    print('updated:', d.get('time_updated'), ' subscriptions:', d.get('subscriptions'))
    links = sorted(set(re.findall(r'filedetails/\?id=(\d+)', d.get('description', ''))) - {args[0]})
    if links:
        print('linked items:', ' '.join(links))
    text = plain(d.get('description', ''))
    print()
    print(text if '--full' in sys.argv else text[:3000] + ('\n... (--full for the rest)' if len(text) > 3000 else ''))


if __name__ == '__main__':
    main()
