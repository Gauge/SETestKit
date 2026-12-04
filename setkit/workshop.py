"""setk workshop <id> [--full]    title, tags, linked items and description
setk workshop comments [<id> ...] [--since <date or time>] [--full]
    Public comments, discussion topics and replies, newest first per item, with UTC dates.
    The author label means the post came from the item's Steam creator.
    Without an id, uses [mod] workshop in the nearest setk.ini (or SETK_CONFIG).
    --since prints posts strictly after a date (2026-12-01) or time (2026-12-01T12:00:00Z).
    Dates and times without an offset are UTC. No dates are saved between calls.
    --full reads every matching post and prints its full text. Otherwise, up to 10 short posts per item.

Steam's public pages need no key or sign-in. For item details, --full prints the whole description.
"""
import argparse
import re
import sys
from datetime import datetime, timezone

from .common import Fail, find_config, read_ini
from .workshop_posts import RateLimited, Steam, activity, clean

SHOWN = 10
TEXT_LIMIT = 240


def plain(bbcode):
    text = re.sub(r'\[url=([^\]]+)\](.*?)\[/url\]', r'\2 (\1)', bbcode, flags=re.S)
    text = re.sub(r'\[\*\]', '  * ', text)
    return re.sub(r'\[/?[a-z0-9]+(=[^\]]*)?\]', '', text)


def info(detail, item, full):
    print(clean(detail.get('title', '')))
    print('tags:', ', '.join(clean(t['tag']) for t in detail.get('tags', [])))
    print('updated:', detail.get('time_updated'), ' subscriptions:', detail.get('subscriptions'))
    links = sorted(set(re.findall(r'filedetails/\?id=([0-9]+)', detail.get('description', ''))) - {item})
    if links:
        print('linked items:', ' '.join(links))
    text = '\n'.join(clean(line) for line in plain(detail.get('description', '')).splitlines())
    print()
    print(text if full else text[:3000] + ('\n... (--full for the rest)' if len(text) > 3000 else ''))


def cutoff(value):
    if not re.fullmatch(r'[0-9]{4}-[0-9]{2}-[0-9]{2}(?:[T ][0-9]{2}:[0-9]{2}'
                        r'(?::[0-9]{2}(?:\.[0-9]{1,6})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})?)?', value):
        raise argparse.ArgumentTypeError('expected YYYY-MM-DD or YYYY-MM-DDTHH:MM:SSZ')
    try:
        value = re.sub(r'\.([0-9]+)', lambda match: '.' + match[1].ljust(6, '0'), value)
        date = datetime.fromisoformat(value.replace('Z', '+00:00'))
        if date.tzinfo is None:
            date = date.replace(tzinfo=timezone.utc)
        return (date - datetime(1970, 1, 1, tzinfo=timezone.utc)).total_seconds()
    except ValueError:
        raise argparse.ArgumentTypeError('expected a valid date or time, e.g. 2026-12-01T12:00:00Z') from None


def show_posts(item, posts, full, since):
    if not posts:
        print(f'{item}: no comments or discussions' + (' since that time' if since is not None else ''))
        return
    shortened = not full and len(posts) > SHOWN
    for post in posts if full else posts[:SHOWN]:
        date = datetime.fromtimestamp(post.timestamp, timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z')
        who = 'author' if post.author else 'player'
        topic = f' [{clean(post.topic)}]' if post.topic else ''
        body = post.text if full else clean(post.text)
        if not full and len(body) + len(topic) > TEXT_LIMIT:
            shortened = True
            if len(topic) > TEXT_LIMIT // 2:
                topic = topic[:TEXT_LIMIT // 2 - 2] + '…]'
            if len(body) > TEXT_LIMIT - len(topic):
                body = body[:TEXT_LIMIT - len(topic) - 1] + '…'
        print(f'{item} {date} {who} {post.kind}{topic}: ' + body.replace('\n', '\n  '))
    if shortened:
        print(f'{item}: ... (--full for all matching posts and text)')


def item_id(value):
    if not re.fullmatch(r'[0-9]{1,20}', value) or not 0 < int(value) < 2**64:
        raise argparse.ArgumentTypeError('expected a numeric Workshop item id')
    return str(int(value))


def main(argv):
    reading = argv[:1] == ['comments']
    parser = argparse.ArgumentParser(prog='setk workshop' + (' comments' if reading else ''), allow_abbrev=False)
    parser.add_argument('id', metavar='id', type=item_id, nargs='*' if reading else None)
    parser.add_argument('--full', action='store_true', help='show all text' + (' and every matching post' if reading else ''))
    if reading:
        parser.add_argument('--since', type=cutoff, metavar='DATE', help='only posts strictly after this ISO date or time (UTC by default)')
    args = parser.parse_intermixed_args(argv[1:] if reading else argv)
    steam = Steam()
    if not reading:
        info(steam.details(args.id), args.id, args.full)
        return 0

    items = args.id
    if not items:
        config = find_config()
        value = read_ini(config).get('mod', {}).get('workshop', '') if config else ''
        try:
            items = [item_id(value)]
        except argparse.ArgumentTypeError:
            raise Fail('pass a Workshop id or set [mod] workshop to the item id in setk.ini') from None
    since = float('-inf') if args.since is None else args.since
    status = 0
    for item in dict.fromkeys(items):
        try:
            posts = activity(steam, item, steam.details(item), since, None if args.full else SHOWN + 1)
        except RateLimited:
            raise
        except Fail as e:
            print(f'setk: {e}', file=sys.stderr)
            status = 2
        else:
            show_posts(item, posts, args.full, args.since)
    return status

