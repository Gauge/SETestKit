"""Read public Workshop comments, discussion topics and their replies."""
import json
import re
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from datetime import datetime, timezone
from html.parser import HTMLParser
from http.client import HTTPException

from .common import Fail

COMMUNITY = 'https://steamcommunity.com'
API = 'https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/'
PAGE_SIZE = 15  # Steam's public discussion page size without cookies
REQUEST_GAP = 1.0
VOID = set('area base br col embed hr img input link meta param source track wbr'.split())
BLOCKS = set('br div li p pre blockquote ul ol hr'.split())


class RateLimited(Fail):
    pass


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Steam:
    def __init__(self):
        self.opener = urllib.request.build_opener(NoRedirect())
        self.next_request = 0

    def read(self, url, what, data=None):
        if data is not None:
            data = urllib.parse.urlencode(data).encode('ascii')
        req = urllib.request.Request(url, data, {'User-Agent': 'setk'})
        time.sleep(max(0, self.next_request - time.monotonic()))
        try:
            with self.opener.open(req, timeout=20) as response:
                return response.read().decode('utf-8', errors='replace')
        except urllib.error.HTTPError as e:
            if e.code == 429:
                raise RateLimited(f'Steam rate limited {what} (HTTP 429). Try again later.') from None
            raise Fail(f'Steam did not give {what} (HTTP {e.code}).') from None
        except (OSError, HTTPException, ValueError) as e:
            raise Fail(f'Steam did not give {what} ({clean(str(e))}).') from None
        finally:
            self.next_request = time.monotonic() + REQUEST_GAP

    def details(self, item):
        what = f'item {item} details'
        try:
            data = json.loads(self.read(API, what, {'itemcount': 1, 'publishedfileids[0]': item}))
            detail, = data['response']['publishedfiledetails']
            result = detail['result']
        except (KeyError, ValueError, TypeError):
            raise layout(what) from None
        if result != 1:
            raise Fail(f'no such public item: {item} (result {clean(str(result))})')
        return detail


def clean(text):
    """Plain text for one terminal line, including when Steam decodes HTML entities."""
    text = ''.join(char for char in text if char.isspace() or unicodedata.category(char) not in ('Cc', 'Cf', 'Cs'))
    return ' '.join(text.split())


def layout(what):
    return Fail(f'Steam gave an unreadable page for {what}. Its layout may have changed.')


def number(value):
    if type(value) is int and value >= 0:
        return value
    if isinstance(value, str) and re.fullmatch(r'[0-9]+', value):
        return int(value)
    raise ValueError('expected an unsigned integer')


class Tag:
    def __init__(self, name, attrs=()):
        self.name = name
        self.attrs = dict(attrs)
        self.classes = (self.attrs.get('class') or '').split()
        self.children = []

    def with_class(self, name):
        return (tag for tag in self.tags() if name in tag.classes)

    def with_id(self, name):
        return next(tag for tag in self.tags() if tag.attrs.get('id') == name)

    def tags(self):
        stack = [iter(self.children)]
        while stack:
            child = next(stack[-1], None)
            if child is None:
                stack.pop()
            elif isinstance(child, Tag):
                yield child
                stack.append(iter(child.children))

    def text(self):
        chunks, stack = [], [(self, iter(self.children))]
        while stack:
            tag, children = stack[-1]
            child = next(children, None)
            if child is None:
                stack.pop()
                if tag.name in BLOCKS:
                    chunks.append('\n')
            elif isinstance(child, str):
                chunks.append(re.sub(r'\s+', ' ', child))
            elif child.name not in ('script', 'style', 'template'):
                if child.name in BLOCKS:
                    chunks.append('\n')
                stack.append((child, iter(child.children)))
        return '\n'.join(line for line in map(clean, ''.join(chunks).split('\n')) if line)


class Page(HTMLParser):
    def __init__(self, html):
        super().__init__()
        self.root = Tag('document')
        self.stack = [self.root]
        self.feed(html)
        self.close()

    def handle_starttag(self, name, attrs):
        tag = Tag(name, attrs)
        self.stack[-1].children.append(tag)
        if name not in VOID:
            self.stack.append(tag)

    def handle_startendtag(self, name, attrs):
        self.stack[-1].children.append(Tag(name, attrs))

    def handle_endtag(self, name):
        for index in range(len(self.stack) - 1, 0, -1):
            if self.stack[index].name == name:
                del self.stack[index:]
                break

    def handle_data(self, data):
        self.stack[-1].children.append(data)


@dataclass(frozen=True)
class Post:
    timestamp: int
    author: bool
    kind: str
    text: str
    topic: str = ''


def timestamp(value):
    seconds = number(value)
    # Reject out-of-range dates here, so the error identifies the page.
    datetime.fromtimestamp(seconds, timezone.utc)
    return seconds


def date_of(tag):
    return timestamp(next(node.attrs['data-timestamp'] for node in tag.with_class('commentthread_comment_timestamp')
                          if 'data-timestamp' in node.attrs))


def by_author(tag, creator):
    if 'data-miniprofile' in tag.attrs:
        return number(tag.attrs['data-miniprofile']) + 76561197960265728 == creator
    match = re.fullmatch(r'https://steamcommunity\.com/profiles/([0-9]+)/?', tag.attrs.get('href', ''))
    if not match:
        raise ValueError('missing profile identity')
    return number(match[1]) == creator


def comment(tag, creator, kind, topic=''):
    author = next(tag.with_class('commentthread_author_link'))
    text = next(tag.with_class('commentthread_comment_text')).text()
    return Post(date_of(tag), by_author(author, creator), kind, text, topic)


def comment_page(raw, start, count, creator, what):
    try:
        data = json.loads(raw)
        if data['success'] is False:
            raise Fail(f'Steam did not give {what} (comments request refused).')
        if data['success'] is not True or number(data['start']) != start:
            raise ValueError('wrong page')
        total = number(data['total_count'])
        root = Page(data['comments_html']).root
        posts = [comment(tag, creator, 'comment') for tag in root.with_class('commentthread_comment')]
        if len(posts) != min(count, max(0, total - start)) or (not posts and root.text()):
            raise ValueError('wrong number of comments')
    except (KeyError, StopIteration, TypeError, ValueError, OSError, OverflowError):
        raise layout(what) from None
    return posts, total


def comments(steam, item, creator, since, limit):
    what = f'item {item} comments'
    url = f'{COMMUNITY}/comment/PublishedFile_Public/render/{creator}/{item}/'
    posts, start = [], 0
    count = 50 if limit is None else limit
    while True:
        raw = steam.read(url, what, {'start': start, 'count': count})
        page, total = comment_page(raw, start, count, creator, what)
        matching = [post for post in page if post.timestamp > since]
        posts.extend(matching)
        start += len(page)
        if start >= total or len(matching) < len(page) or (limit is not None and len(posts) >= limit):
            return posts


def page_total(root, prefix, page, count):
    start, end, total = (number(root.with_id(f'{prefix}_{part}').text())
                         for part in ('pagestart', 'pageend', 'pagetotal'))
    expected_start = (page - 1) * PAGE_SIZE + 1
    if start != expected_start or end != min(start + PAGE_SIZE - 1, total) or count != end - start + 1:
        raise ValueError('wrong page range')
    return total


def discussion_page(raw, item, page, what):
    try:
        root = Page(raw).root
        area = next(tag for tag in root.with_class('forum_area')
                    if re.fullmatch(rf'forum_PublishedFile_[0-9]+_{item}_area', tag.attrs.get('id', '')))
        prefix = area.attrs['id'][:-len('_area')]
        topics = []
        for tag in area.with_id(prefix + '_topics').with_class('forum_topic'):
            topic = number(tag.attrs['data-gidforumtopic'])
            activity = next(tag.with_class('forum_topic_lastpost'))
            topics.append((timestamp(activity.attrs['data-timestamp']), topic))
        return topics, page_total(area, prefix, page, len(topics))
    except (KeyError, StopIteration, TypeError, ValueError, OSError, OverflowError):
        raise layout(what) from None


def topic_page(raw, topic, page, creator, what):
    try:
        root = Page(raw).root
        opening = root.with_id(f'forum_op_{topic}')
        author = next(opening.with_class('forum_op_author'))
        title = opening.with_id(f'forum_op_topic_{topic}').text()
        text = opening.with_id(f'forum_op_content_{topic}').text()
        if not title:
            raise ValueError('missing topic title')
        post = Post(date_of(opening), by_author(author, creator), 'topic', text, title)
        area = next(tag for tag in root.with_class('forumtopic_comments')
                    if re.fullmatch(rf'commentthread_ForumTopic_[0-9]+_[0-9]+_{topic}_area', tag.attrs.get('id', '')))
        prefix = area.attrs['id'][:-len('_area')]
        replies = [comment(tag, creator, 'reply', title)
                   for tag in area.with_id(prefix + '_posts').with_class('commentthread_comment')]
        return post, replies, page_total(area, prefix, page, len(replies))
    except (KeyError, StopIteration, TypeError, ValueError, OSError, OverflowError):
        raise layout(what) from None


def discussion(steam, item, topic, creator, since, limit):
    what = f'item {item} discussion {topic}'
    url = f'{COMMUNITY}/workshop/filedetails/discussion/{item}/{topic}/'
    opening, first, total = topic_page(steam.read(url, what), topic, 1, creator, what)
    posts = [opening] if opening.timestamp > since else []
    # Replies are oldest first on Steam. Start at the end and stop at the cutoff.
    last = max(1, (total + PAGE_SIZE - 1) // PAGE_SIZE)
    recent = []
    for page in range(last, 0, -1):
        replies = first if page == 1 else topic_page(steam.read(f'{url}?ctp={page}', what), topic, page, creator, what)[1]
        matching = [post for post in replies if post.timestamp > since]
        recent.extend(reversed(matching))
        if len(matching) < len(replies) or (limit is not None and len(recent) >= limit):
            break
    return posts + recent


def activity(steam, item, detail, since, limit):
    try:
        creator = number(detail['creator'])
    except (KeyError, TypeError, ValueError):
        raise layout(f'item {item} details (creator)') from None
    posts = comments(steam, item, creator, since, limit)
    threads, page = [], 1
    what = f'item {item} discussions'
    url = f'{COMMUNITY}/sharedfiles/filedetails/discussions/{item}'
    while True:
        topics, total = discussion_page(steam.read(f'{url}?fp={page}' if page > 1 else url, what), item, page, what)
        threads.extend(topic for topic in topics if topic[0] > since)
        if page * PAGE_SIZE >= total:
            break
        page += 1

    posts.sort(key=lambda post: post.timestamp, reverse=True)
    for latest, topic in sorted(set(threads), reverse=True):
        if limit is not None and len(posts) >= limit and latest < posts[limit - 1].timestamp:
            break
        posts.extend(discussion(steam, item, topic, creator, since, limit))
        posts.sort(key=lambda post: post.timestamp, reverse=True)
    return posts
