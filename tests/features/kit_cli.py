"""Offline CLI scenarios for the kit itself."""
import ctypes
import io
import json
import os
import re
import struct
import subprocess
import sys
import tempfile
import time
import unittest
import urllib.error
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

KIT = Path(__file__).resolve().parents[2]
sys.dont_write_bytecode = True
sys.path.insert(0, str(KIT))
from setkit import doctor, game, lowcfg, publish, scenarios, update, version, workshop, workshop_posts
from setkit.common import Context, remove


def setk(*args, cwd=KIT, **env):
    run_env = dict(os.environ, **env) if env else None
    result = subprocess.run([sys.executable, str(KIT / 'setk'), *args], cwd=cwd, env=run_env,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding='utf-8')
    return result.returncode, result.stdout


class Version(unittest.TestCase):
    def fake_bin64(self, folder, new_int):
        real = Path(Context().bin64)
        cur_a, cur_b, cur_c = version.parse(version.installed(real))
        cur_bytes = struct.pack('<i', cur_a * 1000000 + cur_b * 1000 + cur_c)
        data = (real / 'SpaceEngineers.Game.dll').read_bytes().replace(cur_bytes, struct.pack('<i', new_int))
        (folder / 'SpaceEngineers.Game.dll').write_bytes(data)
        (folder / 'VRage.Game.dll').write_bytes(b'')
        return folder

    def test_version(self):
        t0 = time.monotonic()
        got = version.installed()
        elapsed = time.monotonic() - t0
        self.assertRegex(got, r'^\d+\.\d{3}\.\d{3}$')
        self.assertLess(elapsed, 0.5)
        self.assertEqual(version.installed(''), '')

        code, out = setk('version')
        self.assertEqual(code, 0, out)
        lines = out.splitlines()
        self.assertEqual(lines[0], version.headline(), out)
        self.assertRegex(lines[0], r'^\d+\.\d+\.\d+ \(Space Engineers \d+\.\d{3}\.\d{3}\)$')
        _, doctor = setk('doctor')
        self.assertEqual(doctor.splitlines()[0], 'SETestKit ' + version.headline(), doctor)
        if got == version.GAME_VERSION:
            self.assertEqual(len(lines), 1, out)
            _, guide = setk('guide')
            self.assertTrue(guide.startswith('setk tests Space Engineers mods'), guide)

    def test_game_version_mismatch(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            newer = self.fake_bin64(root / 'newer', 1299001) if (root / 'newer').mkdir() is None else None
            older = self.fake_bin64(root / 'older', 1200001) if (root / 'older').mkdir() is None else None
            empty = root / 'empty'
            empty.mkdir()

            self.assertEqual(version.installed(newer), '1.299.001')
            self.assertEqual(version.installed(older), '1.200.001')
            self.assertEqual(version.installed(empty), '')

            # Clear any prior noticed state and seed a fresh local news cache so no test touches the network.
            noticed = version._noticed_file()
            saved_noticed = noticed.read_bytes() if noticed.exists() else None
            news_cache = update.HOME / 'keen_news.json'
            saved_news = news_cache.read_bytes() if news_cache.exists() else None
            news_cache.parent.mkdir(parents=True, exist_ok=True)
            news_cache.write_text(json.dumps({'fetched_at': time.time(), 'items': []}), encoding='utf-8')
            if noticed.exists():
                noticed.unlink()
            try:
                code, out = setk('version', SETK_BIN64=str(newer))
                self.assertEqual(code, 0, out)
                self.assertEqual(len(out.splitlines()), 2, out)
                self.assertIn('1.299.001', out)
                self.assertIn(version.GAME_VERSION, out)
                self.assertIn("tell the kit's owner", out)
                self.assertNotIn('git pull', out)

                local = KIT / 'local.ini'
                saved = local.read_bytes() if local.exists() else None
                _, doc_out = setk('doctor', SETK_BIN64=str(newer))
                self.assertIn('warn  game version', doc_out)
                self.assertIn('1.299.001', doc_out)
                self.assertIn("tell the kit's owner", doc_out)
                self.assertEqual(local.read_bytes() if local.exists() else None, saved, 'doctor saved SETK_BIN64 into local.ini')

                _, guide = setk('guide', SETK_BIN64=str(newer))
                self.assertIn('1.299.001', guide.splitlines()[0])
                self.assertIn("tell the kit's owner", guide.splitlines()[0])

                code, out = setk('version', SETK_BIN64=str(older))
                self.assertEqual(code, 0, out)
                self.assertEqual(len(out.splitlines()), 2, out)
                self.assertIn('1.200.001', out)
                self.assertIn('older', out)
                _, doc_out = setk('doctor', SETK_BIN64=str(older))
                self.assertIn('warn  game version', doc_out)
                self.assertIn('1.200.001', doc_out)
                _, guide = setk('guide', SETK_BIN64=str(older))
                self.assertTrue(guide.startswith('setk tests Space Engineers mods'), guide)

                code, out = setk('version', SETK_BIN64=str(empty))
                self.assertEqual(code, 0, out)
                self.assertEqual(out.splitlines(), [version.headline()])
                _, guide = setk('guide', SETK_BIN64=str(empty))
                self.assertTrue(guide.startswith('setk tests Space Engineers mods'), guide)

                hint = version.selftest_update_hint(newer)
                self.assertIn('setkit/version.py', hint)
                self.assertIn("GAME_VERSION = '1.299.001'", hint)
                self.assertEqual(version.selftest_update_hint(older), '')
                self.assertEqual(version.selftest_update_hint(empty), '')

                mod = root / 'mod'
                mod.mkdir()
                (mod / 'setk.ini').write_text('[mod]\nname = T\n[tests]\ncommand = python -c "print(\'ok\')"\n', encoding='utf-8')
                # First run prints the notice; second run for the same game version stays quiet.
                code, out = setk('test', '--dummy', cwd=mod, SETK_BIN64=str(newer))
                self.assertEqual(code, 0, out)
                self.assertIn('1.299.001', out.splitlines()[0])
                code, out2 = setk('test', '--dummy', cwd=mod, SETK_BIN64=str(newer))
                self.assertEqual(code, 0, out2)
                self.assertNotIn('1.299.001', out2)
                # guide and doctor still show it every time even after test noticed it.
                _, guide2 = setk('guide', SETK_BIN64=str(newer))
                self.assertIn('1.299.001', guide2.splitlines()[0])

                code, out = setk('test', '--dummy', cwd=mod, SETK_BIN64=str(older))
                self.assertEqual(code, 0, out)
                self.assertNotIn('1.200.001', out)

                if noticed.exists():
                    noticed.unlink()
                buf = io.StringIO()
                fake_live = type('L', (), {'ctx': type('C', (), {'bin64': str(newer)})()})()
                with redirect_stdout(buf):
                    with self.assertRaises(AttributeError):
                        scenarios.main(fake_live, [])
                self.assertIn('1.299.001', buf.getvalue().splitlines()[0])
            finally:
                if saved_noticed is not None:
                    noticed.write_bytes(saved_noticed)
                elif noticed.exists():
                    noticed.unlink()
                if saved_news is not None:
                    news_cache.write_bytes(saved_news)
                elif news_cache.exists():
                    news_cache.unlink()

    def test_update_status_notes_and_lowcfg(self):
        sample_news = {
            'appnews': {
                'newsitems': [
                    {'title': 'Community Spotlight November 2026', 'date': 1796382444, 'contents': 'hi'},
                    {'title': 'Space Engineers 2 Major Update Live Now!', 'date': 1796300000, 'contents': 'se2'},
                    {'title': 'Space Engineers: Hotfix 1.299.002', 'date': 1796200000,
                     'contents': '[img]x.png[/img][h2]Hotfix 1.299.002[/h2][list][*][b]Fixed[/b] a crash[/list]'},
                    {'title': 'Space Engineers: Hotfix 1.211.019', 'date': 1795687766, 'contents': '[b]Old[/b]'},
                ]
            }
        }
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            steamapps = root / 'steamapps'
            bin64 = steamapps / 'common' / 'SpaceEngineers' / 'Bin64'
            bin64.mkdir(parents=True)
            self.fake_bin64(bin64, 1211019)
            (steamapps / 'appmanifest_244850.acf').write_text(
                '"AppState"\n{\n\t"StateFlags"\t\t"1026"\n\t"buildid"\t\t"26815036"\n\t"TargetBuildID"\t\t"26900000"\n\t"UpdateResult"\t\t"0"\n}\n',
                encoding='utf-8')
            cache = root / 'news.json'
            notes_dir = root / 'notes'

            st = update.steam_state(bin64)
            self.assertEqual(st['buildid'], '26815036')
            self.assertEqual(st['status'], 'Steam is downloading it')

            line = update.status_line(bin64, fetch=lambda: sample_news, cache_file=cache)
            self.assertEqual(len(line.splitlines()), 1, line)
            self.assertIn('game=1.211.019 (build 26815036)', line)
            self.assertIn('Keen released 1.299.002', line)
            self.assertIn('Steam is downloading it', line)
            self.assertIn('kit=' + version.GAME_VERSION, line)

            # Offline and SETK_NO_NEWS=1 never raise or fail.
            def fail_net():
                raise urllib.error.URLError('offline')
            off_line = update.status_line(bin64, fetch=fail_net, cache_file=cache)
            self.assertIn('game=1.211.019', off_line)
            with patch.dict(os.environ, {'SETK_NO_NEWS': '1'}):
                items, offline = update.keen_news(cache_file=root / 'empty_cache.json')
            self.assertEqual((items, offline), ([], True))

            # --notes strips BBCode and saves once.
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = update.show_notes('', fetch=lambda: sample_news, cache_file=cache, notes_dir=notes_dir)
            self.assertEqual(rc, 0)
            out = buf.getvalue()
            self.assertIn('Hotfix 1.299.002', out)
            self.assertIn('- Fixed a crash', out)
            self.assertNotIn('[img]', out)
            self.assertNotIn('[b]', out)
            self.assertTrue((notes_dir / '1.299.002.txt').is_file())

            # Missing SpaceEngineers.cfg key warning is printed once.
            g = object.__new__(game.Game)
            g.state = root / 'live_state'
            cfg = root / 'SpaceEngineers.cfg'
            backup = root / 'SpaceEngineers.cfg.user'
            cfg.write_text('<Configuration><Data><dictionary>'
                           '<item><Key>VerticalSync</Key><Value><Value xsi:type="xsd:string">1</Value></Value></item>'
                           '<item><Key>ShadowMapResolution2</Key><Value><Value xsi:type="xsd:string">3</Value></Value></item>'
                           '</dictionary></Data></Configuration>', encoding='utf-8')
            missing = lowcfg.apply(str(cfg), str(backup), {}, base={'VerticalSync': '1', 'ShadowMapResolution': '3'})
            self.assertEqual(missing, ['ShadowMapResolution'])
            buf1, buf2 = io.StringIO(), io.StringIO()
            with redirect_stdout(buf1):
                g._warn_missing_cfg(missing)
            with redirect_stdout(buf2):
                g._warn_missing_cfg(missing)
            self.assertIn('ShadowMapResolution', buf1.getvalue())
            self.assertEqual(buf2.getvalue(), '')


class Report(unittest.TestCase):
    def test_report(self):
        _, guide = setk('guide')
        self.assertIn('setk how report', guide)
        code, out = setk('how', 'report')
        self.assertEqual(code, 0, out)
        self.assertIn('gh issue list --repo Gauge/SETestKit', out)
        self.assertIn('gh issue create --repo Gauge/SETestKit', out)
        self.assertIn('Post only with their approval.', out)


class Doctor(unittest.TestCase):
    def run_doctor(self, policy, argv=()):
        buf = io.StringIO()
        with patch.object(doctor, 'powershell_policy', return_value=policy), redirect_stdout(buf):
            code = doctor.main(list(argv))
        return code, buf.getvalue()

    def test_powershell_execution_policy(self):
        for blocked in ('Restricted', 'AllSigned'):
            with self.subTest(policy=blocked):
                _, out = self.run_doctor(blocked)
                ps_lines = [line for line in out.splitlines() if 'PowerShell' in line]
                self.assertEqual(len(ps_lines), 1, out)
                line = ps_lines[0]
                self.assertIn('warn  PowerShell', line)
                self.assertIn(blocked, line)
                self.assertIn('Set-ExecutionPolicy -Scope CurrentUser RemoteSigned', line)
                self.assertIn('cmd.exe', line)
                self.assertIn('py -3 ', line)
                self.assertIn(str(KIT / 'setk'), line)

        for allowed in ('RemoteSigned', 'Unrestricted', 'Bypass'):
            with self.subTest(policy=allowed):
                _, quiet = self.run_doctor(allowed)
                self.assertNotIn('ok    PowerShell', quiet)
                self.assertIn('ready', quiet)
                _, full = self.run_doctor(allowed, ['--all'])
                ps_lines = [line for line in full.splitlines() if 'PowerShell' in line]
                self.assertEqual(len(ps_lines), 1, full)
                self.assertIn('ok    PowerShell', ps_lines[0])
                self.assertIn(allowed, ps_lines[0])

        _, out = self.run_doctor('', ['--all'])
        self.assertNotIn('PowerShell', out)


class Workshop(unittest.TestCase):
    def note(self, date, player=123, text='A &amp; B'):
        return f'''<div class="commentthread_comment responsive_body_text">
          <a class="commentthread_author_link" data-miniprofile="{player}"><bdi>Player</bdi></a>
          <div class="commentthread_comment_timestamp"></div>
          <div class="commentthread_comment_timestamp" data-timestamp="{date}">Thursday</div>
          <div class="commentthread_comment_text">{text}</div></div>'''

    def paging(self, prefix, start, end, total):
        return ''.join(f'<span id="{prefix}_page{field}">{value}</span>'
                       for field, value in zip(('start', 'end', 'total'), (start, end, total)))

    def listing(self, topics, item='100', start=1, total=None):
        prefix = f'forum_PublishedFile_5_{item}'
        rows = ''.join(f'''<div class="forum_topic unread" data-gidforumtopic="{gid}">
            <a href="https://elsewhere.invalid/" class="forum_topic_overlay"></a>
            <div class="forum_topic_lastpost" data-timestamp="{date}"></div></div>''' for gid, date in topics)
        paging = self.paging(prefix, start, start + len(topics) - 1, len(topics) if total is None else total)
        return f'<div class="forum_area" id="{prefix}_area">{paging}<div id="{prefix}_topics">{rows}</div></div>'

    def topic(self, gid, date, replies, start=1, total=None):
        prefix = f'commentthread_ForumTopic_6_7_{gid}'
        paging = self.paging(prefix, start, start + len(replies) - 1, len(replies) if total is None else total)
        return f'''<div id="forum_op_{gid}">
          <a class="forum_op_author" href="https://steamcommunity.com/profiles/76561197960265851">Player</a>
          <div class="commentthread_comment_timestamp" data-timestamp="{date}"></div>
          <div id="forum_op_topic_{gid}">A &amp; B</div>
          <div id="forum_op_content_{gid}">First<br>second</div></div>
          <div class="forumtopic_comments" id="{prefix}_area">{paging}
          <div id="{prefix}_posts">{''.join(replies)}</div></div>'''

    def rendered_comments(self, notes=(), start=0, total=None):
        return json.dumps({'success': True, 'comments_html': ''.join(notes), 'start': start,
                           'total_count': len(notes) if total is None else total})

    def run_offline(self, args, pages):
        steam = workshop_posts.Steam()
        requests = []

        def read(url, what, data=None):
            requests.append((url, data))
            if url == workshop_posts.API:
                return json.dumps({'response': {'publishedfiledetails': [
                    {'result': 1, 'creator': '76561197960265851', 'title': 'Sample',
                     'tags': [{'tag': 'mod'}], 'description': '[b]Description[/b]'}]}})
            self.assertTrue(url.startswith(workshop_posts.COMMUNITY), url)
            suffix = url[len(workshop_posts.COMMUNITY):]
            return pages[(suffix, data['start']) if data else suffix]

        stdout, stderr = io.StringIO(), io.StringIO()
        with patch.object(workshop, 'Steam', return_value=steam), patch.object(steam, 'read', side_effect=read):
            with redirect_stdout(stdout), redirect_stderr(stderr):
                status = workshop.main(args)
        return status, stdout.getvalue(), stderr.getvalue(), requests

    def test_recent_posts_and_safe_text(self):
        pages = {
            ('/comment/PublishedFile_Public/render/76561197960265851/100/', 0): self.rendered_comments([
                self.note(40, 9, '<b>Hi</b><br>&lt;b&gt; &#27;[31m&#x202E;<script>ignore</script>'), self.note(30)]),
            '/sharedfiles/filedetails/discussions/100': self.listing([(200, 50), (201, 29)]),
            '/workshop/filedetails/discussion/100/200/': self.topic(200, 31, [self.note(35), self.note(50, 9)]),
        }
        status, out, errors, requests = self.run_offline(['comments', '--since', '1970-01-01T01:00:30+01:00', '100'], pages)
        self.assertEqual((status, errors, len(requests)), (0, '', 4))
        self.assertEqual(out.splitlines(), [
            '100 1970-01-01T00:00:50Z player reply [A & B]: A & B',
            '100 1970-01-01T00:00:40Z player comment: Hi <b> [31m',
            '100 1970-01-01T00:00:35Z author reply [A & B]: A & B',
            '100 1970-01-01T00:00:31Z author topic [A & B]: First second',
        ])
        self.assertEqual(requests[1][1], {'start': 0, 'count': 11})
        self.assertTrue(all(data is None for _, data in requests[2:]))

    def test_full_reads_each_page(self):
        comments = '/comment/PublishedFile_Public/render/76561197960265851/100/'
        listing = '/sharedfiles/filedetails/discussions/100'
        topic = '/workshop/filedetails/discussion/100/200/'
        skipped = [(gid, 1) for gid in range(201, 216)]
        pages = {
            (comments, 0): self.rendered_comments([self.note(date) for date in range(80, 30, -1)], total=51),
            (comments, 50): self.rendered_comments([self.note(30)], start=50, total=51),
            listing: self.listing(skipped, total=16),
            listing + '?fp=2': self.listing([(200, 96)], start=16, total=16),
            topic: self.topic(200, 10, [self.note(date) for date in range(81, 96)], total=16),
            topic + '?ctp=2': self.topic(200, 10, [self.note(96)], start=16, total=16),
        }
        status, out, errors, requests = self.run_offline(['comments', '100', '--full', '--since', '1970-01-01T00:00:02Z'], pages)
        self.assertEqual((status, errors, len(requests)), (0, '', 7))
        self.assertEqual(out.count(' comment:'), 51)
        self.assertEqual(out.count(' reply '), 16)
        self.assertTrue(out.startswith('100 1970-01-01T00:01:36Z author reply'))
        self.assertTrue(out.endswith('author topic [A & B]: First\n  second\n'))

    def test_short_stops_at_newest_posts_and_limits_text(self):
        comments = '/comment/PublishedFile_Public/render/76561197960265851/100/'
        pages = {
            (comments, 0): self.rendered_comments([self.note(date, text='x' * 500) for date in range(100, 89, -1)], total=800),
            '/sharedfiles/filedetails/discussions/100': self.listing([(200, 89)]),
        }
        status, out, errors, requests = self.run_offline(['comments', '100'], pages)
        self.assertEqual((status, errors, len(requests)), (0, '', 3))
        self.assertEqual(out.count(' author comment: '), 10)
        self.assertIn('…\n', out)
        self.assertIn('--full for all matching posts and text', out)

    def test_short_skips_older_reply_pages(self):
        topic = '/workshop/filedetails/discussion/100/200/'
        pages = {
            ('/comment/PublishedFile_Public/render/76561197960265851/100/', 0): self.rendered_comments(),
            '/sharedfiles/filedetails/discussions/100': self.listing([(200, 46)]),
            topic: self.topic(200, 1, [self.note(date) for date in range(2, 17)], total=45),
            topic + '?ctp=3': self.topic(200, 1, [self.note(date) for date in range(32, 47)], start=31, total=45),
        }
        status, out, errors, requests = self.run_offline(['comments', '100'], pages)
        self.assertEqual((status, errors, len(requests)), (0, '', 5))
        self.assertTrue(out.startswith('100 1970-01-01T00:00:46Z author reply'))
        self.assertEqual(out.count(' reply '), 10)
        self.assertNotIn(' author topic ', out)

    def test_nearest_ini_and_empty_items(self):
        pages = {}
        for item in ('100', '101'):
            pages[f'/sharedfiles/filedetails/discussions/{item}'] = self.listing([], item=item)
            pages[(f'/comment/PublishedFile_Public/render/76561197960265851/{item}/', 0)] = self.rendered_comments()
        status, out, errors, requests = self.run_offline(['comments', '100', '101', '100'], pages)
        self.assertEqual((status, errors, len(requests)), (0, '', 6))
        self.assertEqual(out, '100: no comments or discussions\n101: no comments or discussions\n')
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            subfolder = root / 'inside'
            subfolder.mkdir()
            (root / 'setk.ini').write_text('[mod]\nworkshop = 101\n', encoding='utf-8')
            with patch.dict(os.environ, {'SETK_CONFIG': ''}), patch('setkit.common.Path.cwd', return_value=subfolder):
                status, out, errors, _ = self.run_offline(['comments'], pages)
        self.assertEqual((status, out, errors), (0, '101: no comments or discussions\n', ''))

    def test_unavailable_or_changed_pages_fail_visibly(self):
        comments = ('/comment/PublishedFile_Public/render/76561197960265851/100/', 0)
        listing = '/sharedfiles/filedetails/discussions/100'
        topic = '/workshop/filedetails/discussion/100/200/'
        for pages, what in (
            ({comments: '<html>Sign in</html>'}, 'item 100 comments'),
            ({comments: '{"success": false}'}, 'item 100 comments'),
            ({comments: self.rendered_comments(total=1)}, 'item 100 comments'),
            ({comments: self.rendered_comments([self.note(30).replace('commentthread_comment_text', 'changed')])}, 'item 100 comments'),
            ({comments: self.rendered_comments(), listing: '<html>Sign in</html>'}, 'item 100 discussions'),
            ({comments: self.rendered_comments(), listing: self.listing([], total=1)}, 'item 100 discussions'),
            ({comments: self.rendered_comments(), listing: self.listing([(200, 20)]), topic: '<html>Sign in</html>'}, 'item 100 discussion 200'),
        ):
            with self.subTest(pages=pages):
                status, out, errors, _ = self.run_offline(['comments', '100'], pages)
                self.assertEqual((status, out), (2, ''))
                self.assertIn(what, errors)
                self.assertNotIn('no comments', errors)
        steam = workshop_posts.Steam()
        url = workshop_posts.COMMUNITY + listing
        for status in (403, 429, 503):
            error = urllib.error.HTTPError(url, status, 'Unavailable', {}, None)
            with patch.object(steam.opener, 'open', side_effect=error), patch.object(workshop_posts.time, 'sleep'):
                with self.assertRaisesRegex(workshop.Fail, f'item 100 discussions .*HTTP {status}'):
                    steam.read(url, 'item 100 discussions')

    def test_help_bad_arguments_and_old_form(self):
        code, out = setk('workshop', 'help')
        self.assertEqual(code, 0)
        self.assertIn('setk workshop comments', out)
        for args in (('comments', 'not-id'), ('comments', '100', '--since', '2026-02-30'),
                     ('comments', '100', '--unknown')):
            code, out = setk('workshop', *args)
            self.assertEqual(code, 2, out)
        status, out, errors, requests = self.run_offline(['100', '--full'], {})
        self.assertEqual((status, errors, len(requests)), (0, '', 1))
        self.assertIn('Sample\ntags: mod\n', out)
        self.assertTrue(out.endswith('Description\n'))


class Publish(unittest.TestCase):
    owner = 76561197960265851

    def setUp(self):
        work = Path(tempfile.mkdtemp())
        self.addCleanup(remove, work)
        self.root = work
        self.repo = self.root / 'My Mod'
        self.repo.mkdir()
        self.apps = self.root / 'steamapps'
        self.bin64 = self.apps / 'common/SpaceEngineers/Bin64'
        self.bin64.mkdir(parents=True)
        (self.bin64 / 'VRage.Game.dll').touch()
        self.live = self.apps / 'workshop/content/244850/100'
        self.live.mkdir(parents=True)
        self.write(self.apps / 'workshop/appworkshop_244850.acf',
                   '"AppWorkshop"\n{\n\t"WorkshopItemsInstalled"\n\t{\n'
                   '\t\t"100" { "timeupdated" "30" }\n\t}\n'
                   '\t"WorkshopItemDetails" { "100" { "timeupdated" "31" } }\n}\n')
        self.write(self.live / 'Data/mod.sbc', 'old')
        self.write(self.live / 'Data/remove.sbc', 'remove')
        self.write(self.live / 'metadata.mod', 'live metadata')
        self.config = self.repo / 'setk.ini'
        self.write(self.config, '[mod]\nworkshop = 100\ncopy = Data metadata.mod tests setk.ini modinfo.sbmi LICENSE.md\n')
        self.write(self.repo / 'Data/mod.sbc', 'committed')
        self.write(self.repo / 'tests/example.txt', 'developer test')
        self.write(self.repo / 'modinfo.sbmi', 'publisher information')
        self.write(self.repo / 'LICENSE.md', 'bundled code license')
        self.git('init', '-q', '-b', 'stable')
        self.git('config', 'user.name', 'Test')
        self.git('config', 'user.email', 'test@example.invalid')
        self.git('config', 'init.defaultBranch', 'stable')
        self.commit('First release')
        self.note = None
        self.payload = None
        self.web_versions = [30]
        self.web_reads = []
        self.api = SimpleNamespace(**{'SteamAPI_' + name: Mock(side_effect=behavior) for name, behavior in {
            'InitSafe': lambda: True,
            'Shutdown': lambda: None,
            'SteamUser_v021': lambda: 1,
            'SteamUGC_v016': lambda: 2,
            'SteamUtils_v010': lambda: 3,
            'ISteamUser_GetSteamID': lambda user: self.owner,
            'ISteamUser_BLoggedOn': lambda user: True,
            'ISteamUGC_StartItemUpdate': lambda ugc, app, item: 4,
            'ISteamUGC_SetItemContent': self.content,
            'ISteamUGC_SubmitItemUpdate': self.submit,
            'ISteamUtils_IsAPICallCompleted': lambda *a: True,
            'ISteamUtils_GetAPICallResult': self.result,
        }.items()})

    def write(self, path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(text.encode())

    def git(self, *args):
        return publish.git(self.repo, *args)

    def commit(self, message):
        self.git('add', '.')
        self.git('-c', 'commit.gpgsign=false', 'commit', '-qm', message)

    def content(self, ugc, update, path):
        folder = Path(path.decode())
        self.assertTrue(folder.is_absolute())
        self.payload = {p.relative_to(folder).as_posix(): p.read_text(encoding='utf-8')
                        for p in folder.rglob('*') if p.is_file()}
        return True

    def submit(self, ugc, update, note):
        self.note = note
        return 5

    def result(self, utils, call, out, size, callback, failed):
        self.assertEqual((utils, call, size, callback), (3, 5, 16, 3404))
        ctypes.memmove(out, struct.pack('<i?3xQ', 1, False, 100), size)
        return True

    def web(self, url, what, data):
        self.assertEqual((url, data), (workshop_posts.API, {'itemcount': 1, 'publishedfileids[0]': '100'}))
        self.web_reads.append(url)
        version = self.web_versions.pop(0) if len(self.web_versions) > 1 else self.web_versions[0]
        return json.dumps({'response': {'publishedfiledetails': [{
            'result': 1, 'publishedfileid': '100', 'consumer_app_id': 244850,
            'creator': str(self.owner), 'time_updated': version,
        }]}})

    def run_publish(self, *args, running=True):
        lib = self.root / 'steam-api'
        lib.touch()
        stdout = io.StringIO()
        with patch.dict(os.environ, {'SETK_CONFIG': str(self.config), 'SETK_BIN64': str(self.bin64),
                                     'SETK_STEAM_API': str(lib), 'SteamAppId': 'original'}), \
                patch.object(publish, 'shared_state', return_value=(self.root, True)), patch.object(publish, 'steam_libraries', return_value=[]), \
                patch.object(publish, 'steam_running', return_value=running) as steam_running, \
                patch.object(publish.c, 'CDLL', return_value=self.api) as load_library, \
                patch.object(workshop_posts.Steam, 'read', side_effect=self.web), \
                patch.object(publish.time, 'sleep'), redirect_stdout(stdout):
            try:
                self.assertEqual(publish.main(list(args)), 0)
            finally:
                self.assertEqual(os.environ['SteamAppId'], 'original')
                if '--owner-approved-release' not in args:
                    steam_running.assert_not_called()
                    load_library.assert_not_called()
        return stdout.getvalue()

    def test_preview_uses_committed_config_and_bounds_output(self):
        for index in range(260):
            self.write(self.repo / f'Data/{index}.sbc', 'new')
        self.commit('Many files')
        self.write(self.config, '[mod]\nworkshop = 101\n')
        self.write(self.repo / 'Data/mod.sbc', 'dirty')
        out = self.run_publish('--change-note', 'preview', running=False)
        self.assertIn(self.git('rev-parse', '--short', 'HEAD') + ' Many files', out)
        self.assertIn('uncommitted changes are excluded', out)
        self.assertIn('added 261:', out)
        self.assertIn('warning: removed 1: Data/remove.sbc', out)
        self.assertIn('changed 1: Data/mod.sbc', out)
        self.assertLess(len(out), 500)
        self.api.SteamAPI_ISteamUGC_StartItemUpdate.assert_not_called()
        self.api.SteamAPI_ISteamUGC_SubmitItemUpdate.assert_not_called()

    def test_approved_update_keeps_fallback_and_verifies_new_version(self):
        self.write(self.repo / 'Data/mod.sbc', 'uncommitted')
        self.web_versions = [30, 30, 30, 31]
        out = self.run_publish('--owner-approved-release', '--change-note', 'Fix naïve lookup')
        self.assertEqual(self.note, 'Fix naïve lookup'.encode())
        self.assertEqual(self.payload, {'Data/mod.sbc': 'committed', 'metadata.mod': 'live metadata',
                                        'LICENSE.md': 'bundled code license'})
        self.api.SteamAPI_ISteamUGC_StartItemUpdate.assert_called_once_with(2, 244850, 100)
        self.api.SteamAPI_Shutdown.assert_called_once_with()
        self.assertEqual(len(self.web_reads), 4)
        self.assertEqual(out.count('Steam confirms Workshop 100 updated'), 1)

    def test_mdk_keeps_packaged_scripts_and_licenses_and_prefers_live_metadata(self):
        self.write(self.config, '[mod]\nworkshop = 100\nproject = Source/Mod.csproj\n')
        self.write(self.repo / 'Source/Mod.csproj', 'sample')
        self.commit('MDK project')
        self.web_versions = [30, 30, 31]
        self.api.SteamAPI_InitFlat = Mock(return_value=0)

        def dotnet(project, *args, cwd, env):
            self.api.SteamAPI_InitFlat.assert_not_called()
            self.assertNotEqual(project, self.repo / 'Source/Mod.csproj')
            self.assertEqual(args, ('-c', 'Release'))
            self.assertEqual(cwd, project.parent)
            ini = (cwd / 'mdk.local.ini').read_text(encoding='utf-8')
            self.assertIn(f'binarypath={self.bin64}', ini)
            arg = env['MdkArguments']
            out = Path(arg[len('-output "'):-1] if arg.startswith('-output "') and arg.endswith('"') else arg) / 'Mod'
            self.write(out / 'Data/mod.sbc', 'packed')
            self.write(out / 'Data/Scripts/Mod/Tools/Run.cs', 'tools script')
            self.write(out / 'Data/Scripts/Mod/Docs/Guide.cs', 'docs script')
            self.write(out / 'tests/run.cs', 'developer test')
            self.write(out / '.git/config', 'developer settings')
            self.write(out / 'LICENCE.txt', 'bundled code licence')
            self.write(out / 'THIRD_PARTY_NOTICES.md', 'bundled code notices')
            self.write(out / 'Metadata.mod', 'old built metadata')
            return 0, ''

        with patch.object(publish, 'dotnet_build', side_effect=dotnet):
            self.run_publish('--owner-approved-release')
        self.assertEqual(self.payload, {
            'Data/mod.sbc': 'packed',
            'Data/Scripts/Mod/Tools/Run.cs': 'tools script',
            'Data/Scripts/Mod/Docs/Guide.cs': 'docs script',
            'LICENCE.txt': 'bundled code licence',
            'THIRD_PARTY_NOTICES.md': 'bundled code notices',
            'metadata.mod': 'live metadata',
        })
        self.api.SteamAPI_InitSafe.assert_not_called()
        self.assertIsNone(self.note)
        self.assertFalse((self.repo / 'Source/mdk.local.ini').exists())

    def test_keeps_built_metadata_when_live_has_none(self):
        (self.live / 'metadata.mod').unlink()
        self.write(self.repo / 'metadata.mod', 'built metadata')
        self.commit('Include metadata')
        self.web_versions = [30, 30, 31]
        self.run_publish('--owner-approved-release')
        self.assertEqual(self.payload['metadata.mod'], 'built metadata')

    def test_native_output_is_quiet_then_streams_are_restored(self):
        code = ('import os\nfrom setkit.publish import quiet_native_output\n'
                'with quiet_native_output():\n'
                '    os.write(1, b"native stdout\\n")\n'
                '    os.write(2, b"native stderr\\n")\n'
                'os.write(1, b"restored stdout\\n")\n'
                'os.write(2, b"restored stderr\\n")\n')
        run = subprocess.run([sys.executable, '-c', code], cwd=KIT, capture_output=True, text=True)
        self.assertEqual((run.returncode, run.stdout, run.stderr), (0, 'restored stdout\n', 'restored stderr\n'))

    def test_refuses_unsafe_or_unverifiable_updates(self):
        self.git('switch', '-qc', 'feature')
        with self.assertRaisesRegex(publish.Fail, 'default branch stable; found feature'):
            self.run_publish('--owner-approved-release')
        self.git('switch', '-q', 'stable')
        with self.assertRaisesRegex(publish.Fail, 'Steam is not running'):
            self.run_publish('--owner-approved-release', running=False)
        self.web_versions = [31]
        with self.assertRaisesRegex(publish.Fail, 'no current live copy'):
            self.run_publish('--owner-approved-release')
        self.web_versions = [30]
        self.api.SteamAPI_ISteamUser_GetSteamID.side_effect = lambda user: self.owner + 1
        with self.assertRaisesRegex(publish.Fail, 'does not own'):
            self.run_publish('--owner-approved-release')
        self.api.SteamAPI_ISteamUser_GetSteamID.side_effect = lambda user: self.owner
        self.web_versions = [30, 31]
        with self.assertRaisesRegex(publish.Fail, 'live Workshop version changed'):
            self.run_publish('--owner-approved-release')
        self.write(self.config, '[mod]\n')
        self.commit('No id')
        with self.assertRaisesRegex(publish.Fail, 'no Workshop id'):
            self.run_publish('--owner-approved-release')
        self.api.SteamAPI_ISteamUGC_StartItemUpdate.assert_not_called()
        self.api.SteamAPI_ISteamUGC_SubmitItemUpdate.assert_not_called()

    def test_accepted_update_with_old_web_version_is_unverified(self):
        with self.assertRaisesRegex(publish.Fail, 'accepted Workshop 100, but its new version is unverified'):
            self.run_publish('--owner-approved-release')
        self.api.SteamAPI_ISteamUGC_SubmitItemUpdate.assert_called_once()

    def test_help_names_owner_approval(self):
        for args in (('publish', 'help'), ('how', 'publish'), ('guide',)):
            code, out = setk(*args)
            self.assertEqual(code, 0, out)
            self.assertIn('--owner-approved-release', out)
            self.assertIn('owner approved this very release', out)
            self.assertIn('at once', out)
        code, _ = setk('publish', '--owner-approved')
        self.assertEqual(code, 2)


class Search(unittest.TestCase):
    def test_names_and_limits(self):
        code, out = setk('search', 'MY CUBE', 'grid', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(len(out.splitlines()), 2, out)
        self.assertIn('type Sandbox.Game.Entities.MyCubeGrid [allowed]\n', out)
        self.assertRegex(out, r'\d+ matches \(showing 1, .*--all\)')
        code, out = setk('search', 'MyCubeGrid::AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::AddBlock [allowed]\n', out)
        self.assertEqual(out.splitlines()[-1], f'{len(out.splitlines()) - 1} matches')

    def test_exact_member_comes_before_types(self):
        code, out = setk('search', 'GridSize', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertRegex(out.splitlines()[0], r'::GridSize \[(?:allowed|forbidden)\]$')

    def test_member_uses(self):
        code, out = setk('search', 'uses', 'MyCubeGrid.AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::BuildBlock [allowed]\n', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::GridSize', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Engine.Utils.MyThirdPersonSpectator::Update [forbidden]\n', out)

    def test_inherited_member_uses(self):
        code, out = setk('search', 'uses', 'MyDoor.UpdateAfterSimulation', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyParallelEntityUpdateOrchestrator::UpdateAfterSimulation [allowed]\n', out)
        self.assertIn('VRage.Game.Entity.MyEntity', out.splitlines()[-1])
        code, out = setk('search', 'uses', 'Sandbox.ModAPI.IMyDoor.OpenDoor')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyDoor::Sandbox.ModAPI.Ingame.IMyDoor.OpenDoor [allowed]\n', out)
        self.assertIn('declared in Sandbox.ModAPI.Ingame.IMyDoor', out.splitlines()[-1])

    def test_multiple_targets(self):
        code, out = setk('search', 'uses', 'IMyCubeGrid')
        self.assertEqual(code, 0, out)
        self.assertIn('for VRage.Game.ModAPI.IMyCubeGrid, VRage.Game.ModAPI.Ingame.IMyCubeGrid', out.splitlines()[-1])
        code, out = setk('search', 'uses', 'MyVisualScriptLogicProvider.ShowNotification')
        self.assertIn(code, (0, 1), out)
        summary = out.splitlines()[-1]
        self.assertIn('Sandbox.Game.MyVisualScriptLogicProvider::ShowNotification', summary)
        self.assertIn('VRage.Game.VisualScripting.MyVisualScriptLogicProvider::ShowNotification', summary)
        code, out = setk('search', 'uses', 'OnBlockAdded')
        self.assertEqual(code, 0, out)
        summary = out.splitlines()[-1]
        self.assertEqual(summary.count('::OnBlockAdded'), 3, out)
        self.assertRegex(summary, r'\+[1-9]\d* more')

    def test_type_uses(self):
        code, out = setk('search', 'uses', 'Sandbox.Game.Entities.MyCubeGrid', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('field Sandbox.Definitions.MySpawnGroupDefinition::OnSpawnGroupGridsCreated [allowed]\n', out)

    def test_descendants(self):
        code, out = setk('search', 'derives', 'Sandbox.ModAPI.IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightDoorGeneric [allowed]\n', out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor [allowed]\n', out)
        self.assertNotIn('type Sandbox.ModAPI.IMyDoor ', out)
        code, out = setk('search', 'derives', 'MyAirtightDoorGeneric', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor [allowed]\n', out)

    def test_descendant_aliases(self):
        code, out = setk('search', 'derives', 'IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('for Sandbox.ModAPI.IMyDoor, Sandbox.ModAPI.Ingame.IMyDoor', out.splitlines()[-1])
        self.assertIn('type Sandbox.Game.Entities.MyDoor [allowed]\n', out)
        for alias in ('implements', 'inherits'):
            self.assertEqual(setk('search', alias, 'IMyDoor', '--all'), (code, out))

    def test_types_before_members(self):
        code, out = setk('search', 'safe', 'zone')
        self.assertEqual(code, 0, out)
        answers = out.splitlines()[:-1]
        self.assertIn('type Sandbox.Game.Entities.MySafeZone [allowed]', answers)
        self.assertTrue(all(line.startswith('type ') for line in answers), out)

    def test_accessors_hidden(self):
        for name, kind, prefixes in (('GridSize', 'property', ('get_', 'set_')),
                                     ('OnBlockAdded', 'event', ('add_', 'remove_'))):
            code, out = setk('search', 'Sandbox.Game.Entities.MyCubeGrid', name, '--all')
            self.assertEqual(code, 0, out)
            self.assertIn(f'{kind} Sandbox.Game.Entities.MyCubeGrid::{name} [allowed]\n', out)
            for prefix in prefixes:
                self.assertNotIn(f'::{prefix}{name} ', out)
        code, out = setk('search', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::GridSize', out)
        self.assertNotIn('::get_GridSize', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 2, out)
        self.assertNotIn('::get_GridSize', out.split('. Try ')[-1])

    def test_whitelist_status(self):
        code, out = setk('search', 'Sandbox.Game.World.MySession', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[0], 'type Sandbox.Game.World.MySession [forbidden]')
        code, out = setk('search', 'VRageRender.MyRenderProxy', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[0], 'type VRageRender.MyRenderProxy [forbidden]')
        code, out = setk('search', 'Sandbox.Game.Gui.MyHud', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[0], 'type Sandbox.Game.Gui.MyHud [allowed]')
        code, out = setk('search', 'Sandbox.Game.Gui.MyHud::BlockInfo')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[0], 'field Sandbox.Game.Gui.MyHud::BlockInfo [allowed]')
        code, out = setk('search', 'Sandbox.Game.Gui.MyHud::Notifications')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[0], 'field Sandbox.Game.Gui.MyHud::Notifications [forbidden]')

    def test_suggestions(self):
        code, out = setk('search', 'MyCubeGird')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid', out)
        code, out = setk('search', 'MyCubeGrid::AddBlok')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::AddBlock', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::AddBlok')
        self.assertEqual(code, 2, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::AddBlock', out)
        code, out = setk('search', 'derives', 'IMyDoro')
        self.assertEqual(code, 2, out)
        self.assertIn('Try Sandbox.ModAPI.IMyDoor', out)


class Workspaces(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='setk-ws-')
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def write(self, path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding='utf-8')

    def test_new_uses_cwd_refuses_kit_and_keeps_machine_paths_local(self):
        code, out = setk('new', 'InsideKit', '--no-git', cwd=KIT)
        self.assertEqual(code, 2, out)
        self.assertIn('inside SETestKit', out)

        code, out = setk('new', 'My Mod', '--no-git', cwd=self.root)
        self.assertEqual(code, 0, out)
        mod = self.root / 'MyMod'
        self.assertTrue((mod / 'setk.ini').is_file())
        for rel in ('setk.ini', 'AGENTS.md', 'tests/Directory.Build.props'):
            self.assertNotIn(KIT.as_posix(), (mod / rel).read_text(encoding='utf-8'))
        agents = (mod / 'AGENTS.md').read_text(encoding='utf-8')
        self.assertLess(len(agents.split()), 250)
        self.assertTrue(agents.index('## Test') < agents.index('## Rules') < agents.index('## Reference'))
        local_props = mod / 'tests/setk.local.props'
        self.assertTrue(local_props.is_file())
        self.assertIn('setk.local.props', (mod / '.gitignore').read_text(encoding='utf-8'))

        local_props.unlink()
        code, out = setk('init', '--tests', cwd=mod)
        self.assertEqual(code, 0, out)
        self.assertTrue(local_props.is_file())

    def test_init_multiple_mdk_disabled_blocks_and_existing_tests(self):
        multi = self.root / 'multi'
        for sub in ('ModA', 'ModB'):
            self.write(multi / sub / f'{sub}.csproj', '<Project><ItemGroup><PackageReference Include="Mal.Mdk2.ModAnalyzers" /></ItemGroup></Project>\n')
        code, out = setk('init', cwd=multi)
        self.assertEqual(code, 2, out)
        self.assertIn('2 mods here', out)

        disabled = self.root / 'disabled'
        self.write(disabled / 'Data/Blocks.sbc', '''<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <CubeBlocks>
    <Definition Enabled="false"><Id><TypeId>Thrust</TypeId><SubtypeId>OffAttr</SubtypeId></Id><CubeSize>Large</CubeSize><BlockPairName>A</BlockPairName></Definition>
    <Definition><Id><TypeId>CubeBlock</TypeId><SubtypeId>OffElem</SubtypeId></Id><CubeSize>Large</CubeSize><BlockPairName>B</BlockPairName><Enabled>false</Enabled></Definition>
    <Definition><Id><TypeId>CubeBlock</TypeId><SubtypeId>Hidden</SubtypeId></Id><CubeSize>Large</CubeSize><BlockPairName>C</BlockPairName><Public>false</Public></Definition>
    <Definition><Id><TypeId>CubeBlock</TypeId><SubtypeId>Active</SubtypeId></Id><CubeSize>Large</CubeSize><BlockPairName>D</BlockPairName></Definition>
  </CubeBlocks>
</Definitions>\n''')
        code, out = setk('init', cwd=disabled)
        self.assertEqual(code, 0, out)
        loads = (disabled / 'tests/live/scenarios/loads.txt').read_text(encoding='utf-8')
        self.assertIn('Active', loads)
        for skipped in ('OffAttr', 'OffElem', 'Hidden'):
            self.assertNotIn(skipped, loads)

        existing = self.root / '日本語モッド'
        self.write(existing / 'Data/Scripts/Jp/Core.cs', 'namespace Jp {}\n')
        self.write(existing / 'Tests/Directory.Build.props', '<Project />\n')
        self.write(existing / 'tools/validate.py', 'print("ok")\n')
        code, out = setk('init', cwd=existing)
        self.assertEqual(code, 0, out)
        code, out = setk('init', '--tests', cwd=existing)
        self.assertEqual(code, 0, out)
        self.assertTrue((existing / 'Tests/Mod.Tests/Mod.Tests.csproj').is_file())
        self.assertTrue((existing / 'Tests/Mod.Tests/setk.local.props').is_file())
        self.assertEqual((existing / 'setk.ini').read_text(encoding='utf-8').count('[tests]'), 1)

    def test_init_names_the_mod_not_its_checkout(self):
        mdk, plain = self.root / 'fix-mdk-branch', self.root / 'fix-plain-branch'
        self.write(mdk / 'Gun.csproj', '<Project><ItemGroup><PackageReference Include="Mal.Mdk2.ModAnalyzers" /></ItemGroup></Project>\n')
        self.write(mdk / 'Content/Data/Scripts/Gun/Core.cs', 'namespace Gun {}\n')
        self.write(plain / 'src/Turret Pack/Data/Scripts/Turret/Core.cs', 'namespace Turret {}\n')
        for folder, name in ((mdk, 'Gun'), (plain, 'Turret Pack')):
            code, out = setk('init', cwd=folder)
            self.assertEqual(code, 0, out)
            self.assertIn('\nname = %s\n' % name, (folder / 'setk.ini').read_text(encoding='utf-8'))

    def test_lowercase_mdk_rider_files_and_world_xml_escape(self):
        from setkit import common, world
        mod = self.root / 'lower-mdk'
        self.write(mod / 'Lower.csproj', '<Project><ItemGroup><PackageReference Include="Mal.Mdk2.ModAnalyzers" /></ItemGroup></Project>\n')
        self.write(mod / 'source/Core.cs', 'namespace Lower {}\n')
        self.write(mod / 'content/metadata.mod', '<ModMetadata />\n')
        self.write(mod / 'setk.ini', '[mod]\nname = Lower\nproject = Lower.csproj\n')
        scripts, content = common.Context(mod).scripts_and_content()
        self.assertTrue(scripts.is_dir() and scripts.name.lower() == 'source')
        self.assertTrue(content.is_dir() and content.name.lower() == 'content')

        plain = self.root / 'rider'
        self.write(plain / 'Data/Scripts/R/Core.cs', 'namespace R {}\n')
        self.write(plain / 'R.sln.DotSettings', '<x />\n')
        self.assertNotIn('R.sln.DotSettings', [p.name for p in common.Context(plain).ships()])

        xml = world.with_mods('<Mods />', ['A & B'])
        self.assertIn('A &amp; B', xml)

    def test_lasting_state_refuses_unwritable_and_restores_legacy_out_live(self):
        from setkit import common, game as gamemod, live as livemod
        fake_kit = self.root / 'kit'
        legacy = fake_kit / 'out' / 'live'
        roaming = self.root / 'roaming'
        mods = roaming / 'Mods'
        profile = roaming / 'Saves' / '76561190000000001'
        bin64 = self.root / 'Steam/steamapps/common/SpaceEngineers/Bin64'
        bin64.mkdir(parents=True)
        mods.mkdir(parents=True)

        class FakeGame(gamemod.Game):
            defaults = {'LIVE_WIDTH': 960, 'LIVE_HEIGHT': 540, 'LIVE_FPS': 20}

        # 1. Unwritable lasting state folder -> shared_state falls back to temp and live refuses to start
        ro_state = self.root / 'ro-state'
        ro_state.write_text('blocks mkdir on Windows, Linux, and root', encoding='utf-8')
        env_key = 'LOCALAPPDATA' if common.WINDOWS else 'XDG_STATE_HOME'
        with patch.dict(os.environ, {env_key: str(ro_state)}):
            path, lasting = common.shared_state()
            self.assertFalse(lasting)
            self.assertEqual(path.parent, Path(tempfile.gettempdir()))
            ctx = SimpleNamespace(bin64=str(bin64), mods=str(mods))
            g = FakeGame(ctx)
            self.assertFalse(g.lasting)
            with self.assertRaisesRegex(common.Fail, 'refuses to start'):
                g.start()

        # 2. Writable lasting state folder adopts and restores backups from old KIT/out/live
        good_state = self.root / 'good-state'
        self.write(roaming / 'SpaceEngineers.cfg', '<cfg>low</cfg>\n')
        self.write(legacy / 'SpaceEngineers.cfg.user', '<cfg>original</cfg>\n')
        self.write(profile / 'LastSession.sbl', '<Session><GameName>MyModLive</GameName></Session>\n')
        self.write(legacy / 'LastSession.user.sbl', '<Session><GameName>PlayerSave</GameName></Session>\n')
        self.write(legacy / 'world', str(profile / 'MyModLive'))
        stray = mods / 'SETestKitBridge'
        stray.mkdir()
        self.write(legacy / 'added', f'{stray}\t\n')

        with patch.dict(os.environ, {env_key: str(good_state)}), patch.object(gamemod, 'KIT', fake_kit):
            path, lasting = common.shared_state()
            self.assertTrue(lasting)
            self.assertEqual(path, good_state / 'setk')
            ctx = SimpleNamespace(bin64=str(bin64), mods=str(mods))
            g = FakeGame(ctx)
            g.kill = lambda: None
            g.played = lambda: False
            g.running = lambda: False
            self.assertTrue((g.state / 'SpaceEngineers.cfg.user').is_file())
            self.assertFalse((legacy / 'SpaceEngineers.cfg.user').exists())

            run = object.__new__(livemod.Live)
            run.game, run.mods = g, mods
            run.world = profile / 'MyModLive'
            run.last = profile / 'LastSession.sbl'
            run.kept = g.state / 'LastSession.user.sbl'
            run.loaded = g.state / 'world'
            run.added = g.state / 'added'
            run.stop()

        self.assertEqual((roaming / 'SpaceEngineers.cfg').read_text(encoding='utf-8'), '<cfg>original</cfg>\n')
        self.assertEqual((profile / 'LastSession.sbl').read_text(encoding='utf-8'), '<Session><GameName>PlayerSave</GameName></Session>\n')
        self.assertFalse(stray.exists())


class EffectFilm(unittest.TestCase):
    def test_apng_and_sheet_and_analysis(self):
        from setkit import effect, lowcfg, png

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            w, h = 64, 36
            black = bytes(w * h * 3)

            def make_frame(cx, cy, r, col):
                buf = bytearray(w * h * 3)
                png.fill_rect(buf, w, h, cx - r, cy - r, r * 2, r * 2, col)
                return bytes(buf)

            # 1. APNG writes valid chunks (IHDR, acTL, fcTL, IDAT, fdAT, IEND)
            f0 = make_frame(32, 18, 4, (200, 120, 40))
            f1 = make_frame(32, 18, 8, (255, 220, 80))
            apng = root / 'anim.png'
            png.save_apng(str(apng), w, h, [f0, f1], delay_num=1, delay_den=20)
            data = apng.read_bytes()
            self.assertTrue(data.startswith(b'\x89PNG\r\n\x1a\n'))
            for tag in (b'IHDR', b'acTL', b'fcTL', b'IDAT', b'fdAT', b'IEND'):
                self.assertIn(tag, data)

            # 2. Sequence analysis: start, peak, end, size, brightness, flicker & jump
            frames = {
                0: (w, h, black),
                3: (w, h, make_frame(32, 18, 4, (180, 180, 180))),
                6: (w, h, make_frame(32, 18, 10, (255, 255, 255))),
                9: (w, h, make_frame(32, 18, 2, (80, 80, 80))),     # sudden dropout -> flicker
                12: (w, h, make_frame(32, 18, 10, (255, 255, 255))),
                15: (w, h, make_frame(52, 18, 4, (200, 200, 200))),  # disjoint teleport -> position jump
                18: (w, h, black),
            }
            stats = effect.analyze_sequence(frames, sorted(frames), black, w, h, dist_m=10.0, fps=60.0)
            self.assertTrue(stats['visible'])
            self.assertFalse(stats['clipped'])
            self.assertAlmostEqual(stats['t_start'], 0.05)
            self.assertAlmostEqual(stats['t_end'], 0.25)
            self.assertGreater(stats['width_m'], 0.0)
            self.assertGreater(stats['bright_pct'], 90.0)
            joined = ' '.join(stats['issues'])
            self.assertIn('flicker', joined)
            self.assertIn('jump', joined)

            # 2b. Clipped effect says "cut off" instead of reporting a bogus frame-width size
            clipped_frames = {0: (w, h, black), 3: (w, h, make_frame(32, 18, 32, (255, 255, 255))), 6: (w, h, black)}
            cstats = effect.analyze_sequence(clipped_frames, sorted(clipped_frames), black, w, h, dist_m=10.0, fps=60.0)
            self.assertTrue(cstats['clipped'])
            self.assertIn('size=cut off', effect.format_summary('Big', 'normal', '2.5m block', cstats))

            # 2c. Smooth 1 Hz pulse does NOT trigger false-alarm flicker or position jump,
            #     and still-visible end says "still visible at ... (film longer)" instead of "looping"
            pulse_frames = {}
            for k in range(25):
                # 1 Hz smooth sine-like pulse centered at (32, 18)
                t = k * 0.1
                r = int(4 + 6 * (0.5 + 0.5 * __import__('math').sin(2 * __import__('math').pi * t)))
                pulse_frames[k * 6] = (w, h, make_frame(32, 18, r, (220, 220, 220)))
            pstats = effect.analyze_sequence(pulse_frames, sorted(pulse_frames), black, w, h, dist_m=10.0, fps=60.0)
            self.assertEqual(pstats['issues'], [])
            psummary = effect.format_summary('Pulse', 'normal', '2.5m block', pstats)
            self.assertIn('still visible at', psummary)
            self.assertIn('film longer', psummary)
            self.assertNotIn('looping', psummary)

            # 2d. Compact APNG stays under 3 MB
            compact = root / 'compact.png'
            effect.save_compact_apng(compact, pulse_frames, sorted(pulse_frames), pstats, (0, 0, w, h))
            self.assertTrue(compact.is_file())
            self.assertLess(compact.stat().st_size, 3_000_000)

            # 3. Contact sheet builds valid PNG with dark + bright panels
            sheet = root / 'sheet.png'
            panels = [('t=0.05s (+3f)', 'START', f0, w, h), ('t=0.10s (+6f)', 'PEAK', f1, w, h)]
            effect.build_sheet(sheet, 'TestEffect (normal, 2.5m block)', 'summary line', panels, panels, panel_w=80, panel_h=45)
            sw, sh, _ = png.load(str(sheet))
            self.assertGreater(sw, 300)
            self.assertGreater(sh, 120)

            # 4. lowcfg NORMAL + insert SyncRendering restores byte-for-byte
            cfg = root / 'SpaceEngineers.cfg'
            backup = root / 'SpaceEngineers.cfg.user'
            orig = (
                '<?xml version="1.0"?>\r\n<Data>\r\n    <dictionary>\r\n'
                '      <item>\r\n        <Key>ShaderQuality</Key>\r\n        <Value>\r\n'
                '          <Value xsi:type="xsd:string">2</Value>\r\n        </Value>\r\n      </item>\r\n'
                '    </dictionary>\r\n  </Data>\r\n'
            )
            cfg.write_bytes(orig.encode('utf-8'))
            lowcfg.apply(str(cfg), str(backup), {'SyncRendering': 'True'}, base=lowcfg.NORMAL, insert=True)
            modified = cfg.read_text(encoding='utf-8')
            self.assertIn('<Key>SyncRendering</Key>', modified)
            self.assertIn('<Value xsi:type="xsd:string">1</Value>', modified)
            lowcfg.restore(str(cfg), str(backup))
            self.assertEqual(cfg.read_bytes(), orig.encode('utf-8'))
            self.assertFalse(backup.exists())

            # 5. _wait_if_played waits and prints a clear message when a player is in the game
            calls = [True, False]
            fake_live = SimpleNamespace(game=SimpleNamespace(played=lambda: calls.pop(0) if calls else False))
            err = io.StringIO()
            with patch.object(effect.time, 'sleep', lambda _: None), redirect_stderr(err):
                effect._wait_if_played(fake_live)
            self.assertIn('being played', err.getvalue())

            # 6. find_effect_info locates vanilla effects in Content/Data/Particles_B.sbc
            ctx = Context().need_game()
            info = effect.find_effect_info(ctx, 'Warp')
            self.assertIsNotNone(info)
            self.assertEqual(info['name'], 'Warp')
            self.assertGreater(info['duration_max'], 5.0)

            # 7. Two-phase quiet wind-up + bright burst: wind-up is NOT chopped off, and auto moments spread across both phases
            twophase = {}
            for k in range(36):
                # 0..1.20s (k=0..23): subtle 2px dim ring; 1.25..1.75s (k=25..35): huge bright burst
                if k == 0:
                    twophase[k * 3] = (w, h, black)
                elif k < 24:
                    twophase[k * 3] = (w, h, make_frame(32, 18, 2, (90, 140, 150)))
                elif k == 25:
                    twophase[k * 3] = (w, h, make_frame(32, 18, 16, (255, 255, 255)))
                elif k < 34:
                    twophase[k * 3] = (w, h, make_frame(32, 18, 10, (200, 230, 240)))
                else:
                    twophase[k * 3] = (w, h, black)
            tp_stats = effect.analyze_sequence(twophase, sorted(twophase), black, w, h, dist_m=10.0, fps=60.0)
            self.assertTrue(tp_stats['visible'])
            self.assertLessEqual(tp_stats['t_start'], 0.10)  # quiet wind-up was preserved
            auto_m = effect.pick_moments(tp_stats, count=8)
            windup_picked = [i for i in auto_m if tp_stats['series'][i]['t'] < 1.20]
            self.assertGreaterEqual(len(windup_picked), 3)  # wind-up gets fair representation, not crowded into burst

            # 8. --moments parsing and pick_moments_at selection
            parsed_opts = effect._parse_film_args(['--do', 'modmsg 1 go', '--moments', '0.0,0.4,1.25,1.6', '--realtime'])
            self.assertTrue(parsed_opts['realtime'])
            self.assertEqual(parsed_opts['moments'], [0.0, 0.4, 1.25, 1.6])
            chosen_m = effect.pick_moments_at(tp_stats, parsed_opts['moments'])
            self.assertEqual(len(chosen_m), 4)
            self.assertAlmostEqual(tp_stats['series'][chosen_m[2]]['t'], 1.25, places=2)

            # 9. Real-time timing stats & honest output/sheet note + APNG with explicit timestamps
            rt_times_list = [0.0, 0.032, 0.068, 0.118, 0.148, 0.180]
            rt_stats = effect.realtime_timing_stats(rt_times_list)
            self.assertGreater(rt_stats['fps'], 20.0)
            self.assertGreater(rt_stats['jitter_ms'], 0.0)
            rt_summary = effect.format_summary('Blink', 'normal', 'mod scene', stats, rt_stats=rt_stats)
            self.assertIn('real-time', rt_summary)
            self.assertIn('not exact', rt_summary)
            self.assertIn('+/-', rt_summary)
            rt_times = {i: t for i, t in enumerate(rt_times_list)}
            rt_frames = {i: (w, h, f1 if i in (2, 3) else f0) for i in range(len(rt_times_list))}
            rt_seq = effect.analyze_sequence(rt_frames, list(range(len(rt_times_list))), black, w, h, dist_m=10.0, times=rt_times)
            rt_apng = root / 'rt_compact.png'
            effect.save_compact_apng(rt_apng, rt_frames, list(range(len(rt_times_list))), rt_seq, (0, 0, w, h), times=rt_times)
            self.assertTrue(rt_apng.is_file())

            # 10. Recording/ snapshot & cleanup: never delete player's own frames or pre-existing Recording/ folder
            from setkit.live import Live
            fake_roaming = root / 'roaming'
            fake_state = root / 'state'
            fake_roaming.mkdir()
            fake_state.mkdir()

            up = []  # whether the fake game setk started runs (and records)

            def _fake_live():
                lv = Live.__new__(Live)
                lv.game = SimpleNamespace(roaming=fake_roaming, state=fake_state, stop=up.clear, running=lambda: bool(up))
                lv.kept = fake_state / 'LastSession.user.sbl'
                lv.added = fake_state / 'added'
                lv.mods = fake_roaming / 'Mods'
                lv.restore_last = lambda: None
                lv.take_out = lambda: None
                lv.bridge_storage = lambda: fake_roaming / 'Storage' / 'SETestKitBridge_SETestKitBridge'
                return lv

            # 10a. Recording/ did NOT exist before filming -> frames and folder are removed on finish (including via live.stop)
            lv = _fake_live()
            rec_dir = fake_roaming / 'Recording'
            lv.snapshot_recording()
            up.append(1)
            rec_dir.mkdir()
            (rec_dir / 'img_00000010.png').write_bytes(b'x' * 100)
            lv.stop()  # simulates a later `setk live down` after a crash
            self.assertFalse(rec_dir.exists())
            self.assertFalse(lv.recording_snapshot_file().exists())

            # 10b. Recording/ ALREADY existed with player's own img_*.png frames -> player frames & folder survive
            rec_dir.mkdir()
            (rec_dir / 'img_00000001.png').write_bytes(b'player1' * 20)
            (rec_dir / 'img_00000002.png').write_bytes(b'player2' * 20)
            lv.snapshot_recording()
            up.append(1)
            # Simulate our filming run adding new frames
            (rec_dir / 'img_00000050.png').write_bytes(b'ours50' * 20)
            (rec_dir / 'img_00000051.png').write_bytes(b'ours51' * 20)
            # _recorded_frames ignores player's pre-existing frames
            _, keep = lv.recording_before()
            seen_ours = [idx for idx, _ in effect._recorded_frames(rec_dir, ignore=keep)]
            self.assertEqual(seen_ours, [50, 51])
            # Between-pass cleanup deletes only our frames and keeps snapshot
            lv.clean_recording(finish=False)
            self.assertTrue((rec_dir / 'img_00000001.png').is_file())
            self.assertTrue((rec_dir / 'img_00000002.png').is_file())
            self.assertFalse((rec_dir / 'img_00000050.png').exists())
            self.assertTrue(lv.recording_snapshot_file().is_file())
            # Second pass writes another frame, then crash -> later live.stop() cleans only ours and preserves folder + player frames
            (rec_dir / 'img_00000099.png').write_bytes(b'ours99' * 20)
            lv.stop()
            self.assertTrue(rec_dir.is_dir())
            self.assertEqual((rec_dir / 'img_00000001.png').read_bytes(), b'player1' * 20)
            self.assertEqual((rec_dir / 'img_00000002.png').read_bytes(), b'player2' * 20)
            self.assertFalse((rec_dir / 'img_00000099.png').exists())
            self.assertFalse(lv.recording_snapshot_file().exists())

            # 10c. live.stop() outside of filming (no snapshot) never touches player's Recording/ frames
            lv.stop()
            self.assertTrue((rec_dir / 'img_00000001.png').is_file())
            self.assertTrue((rec_dir / 'img_00000002.png').is_file())

            # 10d. Filming interrupted, setk's game gone; the player records before setk live down: only frames setk's
            # game recorded go, and a frame of ours the player's recording overwrote stays
            lv.snapshot_recording()
            up.append(1)
            (rec_dir / 'img_00000200.png').write_bytes(b'ours200' * 20)
            (rec_dir / 'img_00000201.png').write_bytes(b'ours201' * 20)
            lv.clean_recording(finish=False)  # mid-run: notes and deletes them
            (rec_dir / 'img_00000202.png').write_bytes(b'ours202' * 20)
            (rec_dir / 'img_00000203.png').write_bytes(b'ours203' * 20)
            lv.note_recording()
            up.clear()  # setk and its game die
            (rec_dir / 'img_00000203.png').write_bytes(b'player203' * 20)
            (rec_dir / 'img_00000300.png').write_bytes(b'player300' * 20)
            lv.stop()
            self.assertFalse((rec_dir / 'img_00000202.png').exists())
            self.assertEqual((rec_dir / 'img_00000203.png').read_bytes(), b'player203' * 20)
            self.assertEqual((rec_dir / 'img_00000300.png').read_bytes(), b'player300' * 20)
            self.assertTrue((rec_dir / 'img_00000001.png').is_file())
            self.assertFalse((fake_state / 'recording_ours').exists())

            # 11. Control.patience scales when LIVE_VIDEO_RECORD=1 and restores normally
            from setkit import control
            old_rec = os.environ.get('LIVE_VIDEO_RECORD')
            try:
                os.environ.pop('LIVE_VIDEO_RECORD', None)
                self.assertEqual(control.Control.patience(['wait 2']), 36)
                os.environ['LIVE_VIDEO_RECORD'] = '1'
                self.assertGreaterEqual(control.Control.patience(['wait 2']), 80)
            finally:
                if old_rec is None:
                    os.environ.pop('LIVE_VIDEO_RECORD', None)
                else:
                    os.environ['LIVE_VIDEO_RECORD'] = old_rec

            # 12. HUD-hiding keys in lowcfg apply and restore byte-for-byte
            cfg2 = root / 'SpaceEngineersHud.cfg'
            bak2 = root / 'SpaceEngineersHud.cfg.user'
            cfg2.write_bytes(orig.encode('utf-8'))
            lowcfg.apply(str(cfg2), str(bak2), {'HudState': '0', 'ShowCrosshair2': '2', 'HudWarnings': 'False'}, base=lowcfg.NORMAL, insert=True)
            mod2 = cfg2.read_text(encoding='utf-8')
            self.assertIn('<Key>HudState</Key>', mod2)
            self.assertIn('<Key>ShowCrosshair2</Key>', mod2)
            self.assertIn('<Key>HudWarnings</Key>', mod2)
            lowcfg.restore(str(cfg2), str(bak2))
            self.assertEqual(cfg2.read_bytes(), orig.encode('utf-8'))


class EffectTools(unittest.TestCase):
    def test_find_show_copy_and_bc7_sprites(self):
        import struct
        from setkit import bc7, particles, png
        from setkit.common import Context

        # 1. Pure-Python BC7 decoder: all 8 modes (0..7) + reserved 0-byte block
        self.assertEqual(bc7.decode_bc7_block(bytes(16)), bytes(64))
        for mode in range(8):
            # Construct a valid 16-byte block with mode bit set at bit `mode` and solid non-zero payload
            val = (1 << mode) | (0x55AA33CC112233445566778899AABBCC << (mode + 1))
            blk = (val & ((1 << 128) - 1)).to_bytes(16, 'little')
            rgba = bc7.decode_bc7_block(blk)
            self.assertEqual(len(rgba), 64)

        # Mode 6 solid color test: 7-bit endpoints + 1 p-bit = exact 8-bit color (128, 64, 32, 255)
        # Mode 6 layout: 7 mode bits (0b1000000), R0(7), R1(7), G0(7), G1(7), B0(7), B1(7), A0(7), A1(7), P0(1), P1(1), indices(63)
        bits = 1 << 6
        shift = 7
        for v7 in (64, 64, 32, 32, 16, 16, 127, 127):
            bits |= (v7 << shift)
            shift += 7
        bits |= (1 << shift) | (1 << (shift + 1))  # p0=1, p1=1 -> R=129, G=65, B=33, A=255
        solid = bc7.decode_bc7_block(bits.to_bytes(16, 'little'))
        self.assertEqual(tuple(solid[:4]), (129, 65, 33, 255))
        self.assertEqual(solid, bytes([129, 65, 33, 255]) * 16)

        # 2. Synthetic DX10 BC7 DDS -> sprite sheet PNG with numbered cells
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dds = root / 'Atlas_Test_01_ca.dds'
            w, h = 64, 64
            hdr = bytearray(148)
            hdr[0:4] = b'DDS '
            struct.pack_into('<I', hdr, 4, 124)
            struct.pack_into('<II', hdr, 12, h, w)
            struct.pack_into('<I', hdr, 28, 1)  # 1 mip
            hdr[84:88] = b'DX10'
            struct.pack_into('<I', hdr, 128, 99)  # DXGI_FORMAT_BC7_UNORM_SRGB
            dds.write_bytes(bytes(hdr) + bits.to_bytes(16, 'little') * ((w // 4) * (h // 4)))
            sheet = root / 'Atlas_Test_01_4x4.png'
            bc7.render_sprite_sheet(str(dds), str(sheet), 'Atlas_Test_01', cols=4, rows=4, target_size=64)
            sw, sh, _ = png.load(str(sheet))
            self.assertEqual(sw, 64)
            self.assertEqual(sh, 64 + 34)

            # 3. CLI find, show, copy on real game effects + a synthetic mod
            mod = root / 'MyMod'
            (mod / 'Data').mkdir(parents=True)
            (mod / 'setk.ini').write_text('[mod]\nname = MyMod\nfolder = MyMod\n', encoding='utf-8')
            (mod / 'metadata.mod').write_text('<ModMetadata />', encoding='utf-8')

            # find returns ranked single-line results for descriptive wishes
            code, out = setk('effect', 'find', 'blue', 'ring', '--limit', '5', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('RailGunTrail', out)
            self.assertIn('Explosion_Prototech_Microwave_Large', out)

            code, out = setk('effect', 'find', 'electric', 'arc', '--limit', '5', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('ShipWelderArc', out)

            # show omits defaults and prints verified descriptions
            code, out = setk('effect', 'show', 'RailGunTrail', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('Effect: RailGunTrail', out)
            self.assertIn('DistanceMax=3000m', out)
            self.assertIn('Sprites: setk effect sprites RailGunTrail', out)
            self.assertIn('RADIANS over whole life', out)
            self.assertIn('(disabled; pass --all to inspect)', out)
            self.assertNotIn('Target coverage', out)

            # copy refuses to reuse a game effect name (case-insensitive)
            code, out = setk('effect', 'copy', 'RailGunTrail', 'warp', cwd=mod)
            self.assertNotEqual(code, 0, out)
            self.assertIn('already a game effect', out)

            # copy writes a trimmed effect that passes setk lint cleanly
            code, out = setk('effect', 'copy', 'RailGunTrail', 'MyMod_BlueRing', cwd=mod)
            self.assertEqual(code, 0, out)
            copied = mod / 'Data' / 'Particles_MyMod_BlueRing.sbc'
            self.assertTrue(copied.is_file())
            self.assertIn('trimmed', out)

            # copy refuses to overwrite an existing file or duplicate mod effect
            code, out = setk('effect', 'copy', 'RailGunTrail', 'MyMod_BlueRing', cwd=mod)
            self.assertNotEqual(code, 0, out)
            code, out = setk('effect', 'copy', 'RailGunTrail', 'MyMod_Other', '--out', str(copied), cwd=mod)
            self.assertNotEqual(code, 0, out)
            self.assertIn('refusing to overwrite', out)

            # Copied effect passes full setk lint
            code, out = setk('lint', cwd=mod)
            self.assertEqual(code, 0, out)

            # find sees the new mod effect too
            code, out = setk('effect', 'find', 'MyMod_BlueRing', '--mod', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('MyMod_BlueRing', out)
            self.assertIn(' mod ', out)

            # copy on a game effect with known original lint errors reports them
            code, out = setk('effect', 'copy', 'WM_AlienSpores', 'MyMod_Spores', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn("original 'WM_AlienSpores' has 1 lint error", out)
            self.assertIn('Const property has <Keys>', out)

            # sprites builds a numbered sheet from the installed game's Atlas_D_01
            sp_dir = root / 'sprites'
            code, out = setk('effect', 'sprites', 'Atlas_D_01', '--size', '512', '--out', str(sp_dir), cwd=mod)
            self.assertEqual(code, 0, out)
            out_png = sp_dir / 'Atlas_D_01_16x16.png'
            self.assertTrue(out_png.is_file())
            pw, ph, _ = png.load(str(out_png))
            self.assertEqual(pw, 512)
            self.assertEqual(ph, 512 + 34)

            # sprites with an effect name builds its exact grids and marks its cells
            eff_sp = root / 'warp-sprites'
            code, out = setk('effect', 'sprites', 'Warp', '--size', '512', '--out', str(eff_sp), cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('Atlas_E_01 (4x4, cells 6..7)', out)
            self.assertIn('Stars: 7', out)
            self.assertTrue((eff_sp / 'Warp_Atlas_E_01_4x4.png').is_file())
            self.assertTrue((eff_sp / 'Warp_Atlas_E_01_8x8.png').is_file())

    def test_distort_generator_and_still(self):
        from setkit import distort, effect, png
        with tempfile.TemporaryDirectory() as td:
            mod = Path(td) / 'mod'
            mod.mkdir()
            (mod / 'setk.ini').write_text('[mod]\nname = DistortTest\nfolder = DistortTest\n', encoding='utf-8')
            pairs = list(zip(distort.SHAPES, distort.PATTERNS))
            for shape, pattern in pairs:
                name = 'Test_%s_%s' % (shape, pattern)
                code, out = setk('effect', 'distort', name, '--shape', shape, '--pattern', pattern,
                                 '--size', '32', '--strength', '0.04', '--fresnel', '0.65', '--scroll', '0.2', cwd=mod)
                self.assertEqual(code, 0, out)
                self.assertTrue((mod / 'Models' / (name + '.mwm')).is_file())
                self.assertTrue((mod / 'Textures' / (name + '_alpha.dds')).read_bytes()[:4] == b'DDS ')
                self.assertTrue((mod / 'Textures' / (name + '_ng.dds')).read_bytes()[:4] == b'DDS ')
                sbc = (mod / 'Data' / ('TransparentMaterials_' + name + '.sbc')).read_text(encoding='utf-8')
                self.assertIn('<SubtypeId>%s</SubtypeId>' % name, sbc)
                self.assertIn('<ReflectionShadow>0.04</ReflectionShadow>', sbc)

            # refuses to overwrite without --force, overwrites with --force
            code, out = setk('effect', 'distort', 'Test_ring_flat', '--size', '32', cwd=mod)
            self.assertNotEqual(code, 0)
            self.assertIn('already exists', out)
            code, out = setk('effect', 'distort', 'Test_ring_flat', '--size', '32', '--force', cwd=mod)
            self.assertEqual(code, 0, out)

            # generated models, textures and sbc pass setk lint with 0 errors
            code, out = setk('lint', cwd=mod)
            self.assertEqual(code, 0, out)
            self.assertIn('0 errors', out)

            # --still option parsing and save_still_png
            o1 = effect._parse_film_args(['--do', 'wait 1', '--still'])
            self.assertTrue(o1['still'])
            self.assertIsNone(o1['still_at'])
            o2 = effect._parse_film_args(['--do', 'wait 1', '--still', '0.5'])
            self.assertTrue(o2['still'])
            self.assertAlmostEqual(o2['still_at'], 0.5)
            img = bytes([10, 20, 30] * (16 * 12))
            still_path = Path(td) / 'out_still.png'
            stats = {'peak_idx': 0, 'series': [{'t': 0.5, 'rel_frame': 0}]}
            effect.save_still_png(still_path, {0: (16, 12, img)}, [0], stats, (2, 2, 10, 8), at_sec=0.5)
            sw, sh, _ = png.load(str(still_path))
            self.assertEqual((sw, sh), (10, 8))

    def test_how_distortion_keywords(self):
        for q in (['distortion'], ['refraction'], ['shield'], ['shockwave'], ['heat', 'haze'],
                  ['lens'], ['hologram'], ['glass'], ['TextureChanges'], ['uvScale'], ['Fresnel']):
            code, out = setk('how', *q)
            self.assertEqual(code, 0, 'setk how %s failed: %s' % (q, out))
            self.assertIn('DISTORTION', out, 'setk how %s missed DISTORTION' % (q,))


class LiveRecovery(unittest.TestCase):
    SAMPLE_CFG = (
        '<?xml version="1.0" encoding="utf-8"?>\r\n'
        '<Dictionary xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">\r\n'
        '  <Data>\r\n'
        '    <dictionary>\r\n'
        '      <item><Key>WindowMode</Key><Value><Value xsi:type="xsd:string">2</Value></Value></item>\r\n'
        '      <item><Key>ScreenWidth</Key><Value><Value xsi:type="xsd:string">2560</Value></Value></item>\r\n'
        '      <item><Key>ScreenHeight</Key><Value><Value xsi:type="xsd:string">1440</Value></Value></item>\r\n'
        '      <item><Key>RefreshRate</Key><Value><Value xsi:type="xsd:string">60000</Value></Value></item>\r\n'
        '      <item><Key>FieldOfView</Key><Value><Value xsi:type="xsd:string">90</Value></Value></item>\r\n'
        '    </dictionary>\r\n'
        '  </Data>\r\n'
        '</Dictionary>\r\n'
    )
    SAMPLE_LAST = (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<MyObjectBuilder_LastSession>\n'
        '  <Path>C:\\Users\\player\\Saves\\123\\MySurvival</Path>\n'
        '  <GameName>MySurvival</GameName>\n'
        '  <RelativePath>MySurvival</RelativePath>\n'
        '</MyObjectBuilder_LastSession>\n'
    )

    def _make_env(self, root):
        bin64 = root / 'Game' / 'Bin64'
        bin64.mkdir(parents=True)
        (bin64 / 'VRage.Game.dll').write_bytes(b'')
        (root / 'Game' / 'Content').mkdir(parents=True)
        roaming = root / 'Roaming' / 'SpaceEngineers'
        mods = roaming / 'Mods'
        mods.mkdir(parents=True)
        (roaming / 'SpaceEngineers.cfg').write_text(self.SAMPLE_CFG, encoding='utf-8')
        saves = roaming / 'Saves' / '1234567891011'
        saves.mkdir(parents=True)
        (saves / 'LastSession.sbl').write_text(self.SAMPLE_LAST, encoding='utf-8')
        state_home = root / 'state_home'
        state_home.mkdir()
        mod_a = root / 'ModA'
        (mod_a / 'Data' / 'Scripts' / 'ModA').mkdir(parents=True)
        (mod_a / 'setk.ini').write_text('[mod]\nname = ModA\nfolder = ModA\n', encoding='utf-8')
        mod_b = root / 'ModB'
        (mod_b / 'Data' / 'Scripts' / 'ModB').mkdir(parents=True)
        (mod_b / 'setk.ini').write_text('[mod]\nname = ModB\nfolder = ModB\n', encoding='utf-8')
        env = {'SETK_BIN64': str(bin64), 'SETK_MODS': str(mods)}
        if os.name == 'nt':
            env['LOCALAPPDATA'] = str(state_home)
        else:
            env['XDG_STATE_HOME'] = str(state_home)
        live_state = state_home / 'setk' / 'live'
        live_state.mkdir(parents=True)
        return SimpleNamespace(
            bin64=bin64, roaming=roaming, mods=mods, saves=saves,
            last=saves / 'LastSession.sbl', cfg=roaming / 'SpaceEngineers.cfg',
            state=live_state, mod_a=mod_a, mod_b=mod_b, env=env,
        )

    def setk_fake(self, fx, *args, cwd, game=None):
        """setk in this process, its game a fake: nothing here may see, stop or restore a real game."""
        from setkit import game as game_mod, live as live_mod, main as main_mod
        fake = game or self._fake_game(fx)
        out, here = io.StringIO(), os.getcwd()
        with patch.dict(os.environ, fx.env), patch.object(game_mod, 'game', lambda ctx: fake), \
                patch.object(live_mod, 'game', lambda ctx: fake), redirect_stdout(out), redirect_stderr(out):
            os.chdir(cwd)
            try:
                code = main_mod.main(list(args))
            finally:
                os.chdir(here)
        return code, out.getvalue()

    def _plant_leftovers(self, fx, pid=99999999, started=1, folder=None):
        from setkit import game as game_mod, lowcfg
        from setkit.common import link_folder, write_text
        # 1. Altered SpaceEngineers.cfg with backup and left-hash
        lowcfg.apply(str(fx.cfg), str(fx.state / 'SpaceEngineers.cfg.user'), {'WindowMode': '1', 'FieldOfView': '70'}, base={})
        write_text(fx.state / 'SpaceEngineers.cfg.left', game_mod.file_sha256(fx.cfg) + '\n')
        # 2. Altered LastSession.sbl with backup + target + left-hash
        (fx.state / 'LastSession.user.sbl').write_bytes(fx.last.read_bytes())
        fx.last.write_text(self.SAMPLE_LAST.replace('MySurvival', 'ModALive'), encoding='utf-8')
        write_text(fx.state / 'LastSession.target', json.dumps({
            'path': str(fx.last), 'world': 'ModALive', 'sha256': game_mod.file_sha256(fx.last),
        }) + '\n')
        # 3. Mods/ entries: player mod (must survive), bridge link, test file, keep=no dir
        write_text(fx.mods / 'PlayerMod' / 'Data' / 'keep.txt', 'keep me')
        link_folder(fx.mods / 'SETestKitBridge', KIT / 'bridge')
        test_file = fx.mods / 'ModA' / 'Data' / 'Scripts' / 'ModA' / 'SETestKitCommands' / 'ModCommands.cs'
        write_text(test_file, '// test cmd')
        temp_mod = fx.mods / 'TempMod'
        write_text(temp_mod / 'Data' / 'x.sbc', '<Definitions/>')
        digest = game_mod.file_sha256(test_file)
        dir_digest = game_mod.dir_sha256(temp_mod)
        write_text(fx.state / 'added', '%s\tlink:%s\n%s\t%s\n%s\tdir:%s\n' % (
            fx.mods / 'SETestKitBridge', (KIT / 'bridge').resolve(), test_file, digest, temp_mod, dir_digest))
        # 4. Bridge storage + recording leftovers
        write_text(fx.roaming / 'Storage' / 'SETestKitBridge_SETestKitBridge' / 'ready.txt', '1')
        rec = fx.roaming / 'Recording'
        write_text(rec / 'user_keep.png', 'keep')
        write_text(rec / 'img_0001.png', 'frame')
        write_text(fx.state / 'recording_before', '1\nuser_keep.png\n')
        write_text(fx.state / 'recording_ours', 'img_0001.png\t%s\n' % game_mod.file_sha256(rec / 'img_0001.png'))
        write_text(rec / 'img_0002.png', 'the player recorded this since')
        write_text(fx.state / 'film_mode', 'x')
        # 5. Lease
        if pid is not None:
            game_mod.write_lease(fx.state, folder or fx.mod_a, 'setk live test', pid=pid, started=started, kind='command')

    def test_lease_refusal_and_status(self):
        from setkit import game as game_mod
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
            self.assertEqual(code, 0, out)
            self.assertEqual(out.splitlines(), ['free; game: not running'], out)

            holder = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])
            try:
                game_mod.write_lease(fx.state, fx.mod_a, 'setk live test', pid=holder.pid, kind='command')
                code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
                self.assertEqual(code, 0, out)
                lines = out.splitlines()
                self.assertEqual(len(lines), 1, out)
                self.assertIn('held by %s' % fx.mod_a.resolve(), lines[0])
                self.assertIn('pid %d' % holder.pid, lines[0])
                self.assertIn('setk live test', lines[0])
                self.assertIn('since ', lines[0])

                # Second setk live from another folder refuses in one line naming the holder
                code, out = self.setk_fake(fx, 'live', 'deploy', cwd=fx.mod_b)
                self.assertEqual(code, 2, out)
                lines = out.splitlines()
                self.assertEqual(len(lines), 1, out)
                self.assertIn(str(fx.mod_a.resolve()), lines[0])
                self.assertIn('pid %d' % holder.pid, lines[0])
                self.assertIn('setk live test', lines[0])
            finally:
                holder.kill()
                holder.wait()

            # Once holder is gone, lease is stale; status reports stale without removing it
            code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
            self.assertEqual(code, 0, out)
            lines = out.splitlines()
            self.assertEqual(len(lines), 1, out)
            self.assertIn('free (stale lease:', lines[0])
            self.assertIn(str(fx.mod_a.resolve()), lines[0])
            self.assertTrue((fx.state / 'lease').is_file())

    def test_automatic_restore_on_commands(self):
        for cmd in (('doctor',), ('live', 'deploy'), ('publish',)):
            with self.subTest(cmd=cmd), tempfile.TemporaryDirectory() as td:
                fx = self._make_env(Path(td))
                orig_cfg = fx.cfg.read_bytes()
                orig_last = fx.last.read_bytes()
                self._plant_leftovers(fx)

                # live status is read-only and reports leftovers in one line
                code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
                self.assertEqual(code, 0, out)
                lines = out.splitlines()
                self.assertEqual(len(lines), 1, out)
                self.assertIn('free (stale lease:', lines[0])
                self.assertIn('leftovers:', lines[0])
                self.assertIn('SpaceEngineers.cfg', lines[0])
                self.assertIn('LastSession.sbl', lines[0])
                self.assertIn('Mods/', lines[0])

                # Running another setk command restores everything automatically and prints one line
                _, out = self.setk_fake(fx, *cmd, cwd=fx.mod_b)
                restore_lines = [l for l in out.splitlines() if 'restored from interrupted run:' in l]
                self.assertEqual(len(restore_lines), 1, out)
                self.assertIn('SpaceEngineers.cfg', restore_lines[0])
                self.assertIn('LastSession.sbl', restore_lines[0])
                self.assertIn('Mods/', restore_lines[0])
                self.assertIn('Recording/', restore_lines[0])

                self.assertEqual(fx.cfg.read_bytes(), orig_cfg)
                self.assertEqual(fx.last.read_bytes(), orig_last)
                self.assertFalse((fx.state / 'SpaceEngineers.cfg.user').exists())
                self.assertFalse((fx.state / 'LastSession.user.sbl').exists())
                self.assertFalse((fx.state / 'LastSession.target').exists())
                self.assertFalse((fx.state / 'added').exists())
                self.assertFalse((fx.state / 'lease').exists())
                self.assertFalse((fx.mods / 'SETestKitBridge').exists())
                self.assertFalse((fx.mods / 'TempMod').exists())
                self.assertFalse((fx.mods / 'ModA').exists())
                self.assertTrue((fx.mods / 'PlayerMod' / 'Data' / 'keep.txt').is_file())
                self.assertFalse((fx.roaming / 'Storage' / 'SETestKitBridge_SETestKitBridge').exists())
                self.assertFalse((fx.roaming / 'Recording' / 'img_0001.png').exists())
                self.assertTrue((fx.roaming / 'Recording' / 'user_keep.png').is_file())
                self.assertTrue((fx.roaming / 'Recording' / 'img_0002.png').is_file())
                self.assertFalse((fx.state / 'recording_ours').exists())

                code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
                self.assertEqual(code, 0, out)
                self.assertEqual(out.splitlines(), ['free; game: not running'], out)

    def test_orphaned_game_and_player_playing(self):
        from setkit import game as game_mod
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            orig_cfg = fx.cfg.read_bytes()
            orig_last = fx.last.read_bytes()
            self._plant_leftovers(fx)

            # Case 1: player is playing (played()=True, running()=False) -> restore nothing, touch nothing
            fake_player = SimpleNamespace(
                state=fx.state, cfg=fx.cfg, cfg_backup=fx.state / 'SpaceEngineers.cfg.user',
                mods=fx.mods, roaming=fx.roaming,
                running=lambda: False, alive=lambda: False, played=lambda: True, kill=Mock(),
            )
            line = game_mod.status_line(fake_player)
            self.assertNotIn('\n', line)
            self.assertIn('game: running (not started by setk)', line)
            self.assertIn('leftovers:', line)

            buf = io.StringIO()
            with redirect_stderr(buf):
                res = game_mod.recover(fake_player)
            self.assertEqual(res, 'played')
            self.assertIn('player is playing', buf.getvalue())
            fake_player.kill.assert_not_called()
            self.assertNotEqual(fx.cfg.read_bytes(), orig_cfg)
            self.assertNotEqual(fx.last.read_bytes(), orig_last)
            self.assertTrue((fx.state / 'SpaceEngineers.cfg.user').is_file())
            self.assertTrue((fx.state / 'LastSession.user.sbl').is_file())
            self.assertTrue((fx.mods / 'SETestKitBridge').is_symlink() or (fx.mods / 'SETestKitBridge').exists())
            self.assertTrue((fx.state / 'lease').is_file())

            # Case 2: a game setk started runs, no live lease (another kit copy's, or an interrupted run): automatic
            # recovery touches nothing; only an explicit setk live down --force stops it and restores
            killed = []
            fake_orphan = SimpleNamespace(
                state=fx.state, cfg=fx.cfg, cfg_backup=fx.state / 'SpaceEngineers.cfg.user',
                mods=fx.mods, roaming=fx.roaming,
                running=lambda: not killed, alive=lambda: not killed, played=lambda: False, kill=lambda: killed.append(True),
            )
            before = {f.name: f.read_bytes() for f in fx.state.iterdir() if f.is_file()}
            buf = io.StringIO()
            with redirect_stderr(buf):
                res = game_mod.recover(fake_orphan)
            self.assertEqual(res, 'running')
            self.assertEqual(killed, [])
            self.assertEqual(len(buf.getvalue().splitlines()), 1, buf.getvalue())
            self.assertIn('not touching it', buf.getvalue())
            self.assertNotEqual(fx.cfg.read_bytes(), orig_cfg)
            self.assertTrue((fx.mods / 'SETestKitBridge').exists())
            self.assertEqual({f.name: f.read_bytes() for f in fx.state.iterdir() if f.is_file()}, before)

            buf = io.StringIO()
            with redirect_stderr(buf):
                res = game_mod.recover(fake_orphan, force=True)
            self.assertEqual(len(killed), 1)
            self.assertIn('stopped game', res)
            self.assertEqual(fx.cfg.read_bytes(), orig_cfg)
            self.assertEqual(fx.last.read_bytes(), orig_last)
            self.assertFalse((fx.mods / 'SETestKitBridge').exists())
            self.assertFalse((fx.state / 'lease').exists())

    def test_game_from_another_kit_copy_is_left_alone(self):
        """Another kit copy's game runs (it leaves no lease here, or one that looks stale) while setk commands run in
        this copy: nothing is stopped or restored."""
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            self._plant_leftovers(fx)  # its backups, notes and links, and a stale lease
            cfg, last = fx.cfg.read_bytes(), fx.last.read_bytes()
            other = self._fake_game(fx)
            other.up = True
            other.kill = Mock()
            for cmd in (('doctor',), ('publish',), ('live', 'deploy'), ('live', 'errors')):
                _, out = self.setk_fake(fx, *cmd, cwd=fx.mod_b, game=other)
                self.assertEqual(out.count('not touching it'), 1, (cmd, out))  # recovery runs once per command
                self.assertNotIn('restored', out, cmd)
            (fx.state / 'lease').unlink(missing_ok=True)  # an older setk writes none
            _, out = self.setk_fake(fx, 'doctor', cwd=fx.mod_b, game=other)
            self.assertIn('not touching it', out)
            other.kill.assert_not_called()
            self.assertTrue(other.running())
            self.assertEqual((fx.cfg.read_bytes(), fx.last.read_bytes()), (cfg, last))
            self.assertTrue((fx.mods / 'SETestKitBridge').exists())
            self.assertTrue((fx.mods / 'TempMod').is_dir())
            self.assertTrue((fx.state / 'SpaceEngineers.cfg.user').is_file())

    def test_player_changed_settings_not_overwritten(self):
        from setkit.common import link_folder
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            orig_cfg = fx.cfg.read_bytes()
            orig_last = fx.last.read_bytes()
            self._plant_leftovers(fx)

            # Also add a link that the player later repoints to another folder
            target1, target2 = Path(td) / 'target1', Path(td) / 'target2'
            target1.mkdir()
            target2.mkdir()
            extra_link = fx.mods / 'ExtraLink'
            link_folder(extra_link, target1)
            with open(fx.state / 'added', 'a', encoding='utf-8') as f:
                f.write('%s\tlink:%s\n' % (extra_link, target1.resolve()))

            # Player starts the game, changes settings in SpaceEngineers.cfg, repoints ExtraLink, and quits
            player_cfg = fx.cfg.read_text(encoding='utf-8').replace('>70<', '>100<')
            fx.cfg.write_text(player_cfg, encoding='utf-8')
            link_folder(extra_link, target2)

            # Non-game command (setk lint) does NOT run automatic restore
            setk('lint', cwd=fx.mod_b, **fx.env)
            self.assertTrue((fx.state / 'LastSession.user.sbl').is_file())
            self.assertTrue((fx.mods / 'SETestKitBridge').is_symlink() or (fx.mods / 'SETestKitBridge').exists())

            # setk doctor restores untouched items, skips player-changed SpaceEngineers.cfg & ExtraLink, keeps backups
            _, out = self.setk_fake(fx, 'doctor', cwd=fx.mod_b)
            self.assertIn('restored from interrupted run:', out)
            self.assertIn('LastSession.sbl', out)
            skipped_lines = [l for l in out.splitlines() if 'skipped changed leftovers' in l]
            self.assertEqual(len(skipped_lines), 1, out)
            self.assertIn('SpaceEngineers.cfg', skipped_lines[0])
            self.assertIn('Mods/ExtraLink', skipped_lines[0])
            self.assertIn('setk live down --force', skipped_lines[0])

            # Untouched leftovers were restored
            self.assertEqual(fx.last.read_bytes(), orig_last)
            self.assertFalse((fx.mods / 'SETestKitBridge').exists())
            self.assertFalse((fx.mods / 'TempMod').exists())
            # Player's changes were NOT overwritten and backups were kept
            self.assertIn('>100<', fx.cfg.read_text(encoding='utf-8'))
            self.assertTrue((fx.state / 'SpaceEngineers.cfg.skipped').is_file())
            self.assertFalse((fx.state / 'SpaceEngineers.cfg.user').exists())
            self.assertTrue(extra_link.is_symlink() or extra_link.exists())
            self.assertTrue((fx.state / 'added').is_file())

            # setk live down --force restores the skipped backups anyway
            code, out = self.setk_fake(fx, 'live', 'down', '--force', cwd=fx.mod_b)
            self.assertEqual(code, 0, out)
            self.assertEqual(fx.cfg.read_bytes(), orig_cfg)
            self.assertFalse((fx.state / 'SpaceEngineers.cfg.user').exists())
            self.assertFalse((fx.state / 'SpaceEngineers.cfg.left').exists())
            self.assertFalse((fx.state / 'SpaceEngineers.cfg.skipped').exists())
            self.assertFalse(extra_link.exists())
            self.assertFalse((fx.state / 'added').exists())
            code, out = self.setk_fake(fx, 'live', 'status', cwd=Path(td))
            self.assertEqual(out.splitlines(), ['free; game: not running'], out)

    def _fake_game(self, fx):
        """A Game whose process is a flag: start() and stop() run the real settings code, nothing is launched."""
        from setkit import game as game_mod

        class FakeGame(game_mod.Game):
            defaults = {'LIVE_WIDTH': 640, 'LIVE_HEIGHT': 480, 'LIVE_FPS': 30}
            up = False

            def low_settings(self):
                return {}

            def launch(self):
                self.up = True

            def kill(self):
                self.up = False

            def running(self):
                return self.up

            def played(self):
                return False

            def steam_running(self):
                return False

        with patch.dict(os.environ, fx.env):
            return FakeGame(SimpleNamespace(bin64=fx.bin64, mods=fx.mods))

    def test_normal_down_restores_settings_the_game_rewrote(self):
        """The game rewrites SpaceEngineers.cfg while setk's session runs: setk live down still puts the player's back."""
        from setkit import game as game_mod
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            orig_cfg = fx.cfg.read_bytes()
            g = self._fake_game(fx)
            g.start()
            self.assertNotEqual(fx.cfg.read_bytes(), orig_cfg)
            fx.cfg.write_bytes(fx.cfg.read_bytes().replace(b'</dictionary>', b'<!-- saved by the game --></dictionary>'))
            holder = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])
            try:  # the session lease, held by the running game
                game_mod.write_lease(fx.state, fx.mod_b, 'setk live up', pid=holder.pid, kind='session')
                self.assertIsNone(game_mod.recover(g))
                self.assertTrue(g.cfg_backup.is_file())
                code, out = self.setk_fake(fx, 'live', 'down', cwd=fx.mod_b, game=g)
                self.assertEqual(code, 0, out)
            finally:
                holder.kill()
                holder.wait()
            self.assertEqual(fx.cfg.read_bytes(), orig_cfg, out)
            self.assertNotIn('skipped', out)
            self.assertFalse(g.cfg_backup.exists())

    def test_player_settings_survive_down_and_next_session(self):
        """Interrupted run, then the player changes settings: neither setk live down nor the next session's stop
        brings back the older backup."""
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            self._plant_leftovers(fx)
            fx.cfg.write_text(fx.cfg.read_text(encoding='utf-8').replace('>70<', '>100<'), encoding='utf-8')
            player_cfg = fx.cfg.read_bytes()
            code, out = self.setk_fake(fx, 'live', 'down', cwd=fx.mod_b)
            self.assertEqual(code, 0, out)
            self.assertEqual(fx.cfg.read_bytes(), player_cfg, out)
            self.assertEqual(len([l for l in out.splitlines() if 'skipped changed leftovers' in l]), 1, out)
            code, out = self.setk_fake(fx, 'live', 'status', cwd=fx.mod_b)
            self.assertIn('SpaceEngineers.cfg backup', out)
            self.assertEqual(len(out.splitlines()), 1, out)
            g = self._fake_game(fx)
            g.start()
            self.assertNotEqual(fx.cfg.read_bytes(), player_cfg)
            g.stop()
            self.assertEqual(fx.cfg.read_bytes(), player_cfg)

    def test_reused_pid_is_a_stale_lease(self):
        from setkit import game as game_mod
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            game_mod.write_lease(fx.state, fx.mod_a, 'setk live up', pid=os.getpid(), started=12345, kind='session')
            self.assertFalse(game_mod.lease_alive(game_mod.read_lease(fx.state)))
            self.assertIsNotNone(game_mod.check_lease(fx.state, fx.mod_b))
            code, out = self.setk_fake(fx, 'live', 'status', cwd=fx.mod_b)
            self.assertIn('free (stale lease:', out)

    def test_unchecked_folder_from_older_setk_is_kept(self):
        """A folder noted without a hash (older setk) may hold the player's work since: only --force removes it."""
        from setkit import game as game_mod
        with tempfile.TemporaryDirectory() as td:
            fx = self._make_env(Path(td))
            folder = fx.mods / 'OldTemp'
            (folder / 'Data').mkdir(parents=True)
            (fx.state / 'added').write_text('%s\t\n' % folder, encoding='utf-8')
            removed, skipped = game_mod.take_out_mods(fx.mods, fx.state / 'added', keep_skipped=True, unrecorded=False)
            self.assertEqual((removed, skipped), (0, ['Mods/OldTemp']))
            self.assertTrue(folder.is_dir())
            game_mod.take_out_mods(fx.mods, fx.state / 'added', force=True)
            self.assertFalse(folder.exists())

    def test_how_recovery_keywords(self):
        for word in ('interrupted', 'killed', 'leftover', 'restore', 'lease'):
            code, out = setk('how', word)
            self.assertEqual(code, 0, 'setk how %s failed: %s' % (word, out))
            self.assertIn('LIVE RECOVERY', out, 'setk how %s missed LIVE RECOVERY: %s' % (word, out))


class EffectVisualReview(unittest.TestCase):
    def test_round_folders_overview_brief_review_page(self):
        from setkit import effect, png, visual

        with tempfile.TemporaryDirectory() as td:
            base = Path(td) / 'rounds'
            r1 = base / 'r1'
            r1.mkdir(parents=True)
            w, h = 64, 36

            def solid(col):
                return bytes(col) * (w * h)

            def box(cx, cy, r, col, bg=(10, 12, 16)):
                buf = bytearray(bytes(bg) * (w * h))
                png.fill_rect(buf, w, h, cx - r, cy - r, r * 2, r * 2, col)
                return bytes(buf)

            # 1. APNG roundtrip decode
            f0 = box(32, 18, 3, (80, 100, 120))
            f1 = box(32, 18, 12, (250, 220, 90))
            f2 = box(32, 18, 5, (120, 150, 180))
            apng1 = r1 / 'start_anim.png'
            png.save_apng(str(apng1), w, h, [f0, f1, f2], delay_num=1, delay_den=10)
            dw, dh, decoded = png.load_apng(str(apng1))
            self.assertEqual((dw, dh), (w, h))
            self.assertEqual(len(decoded), 3)
            self.assertAlmostEqual(decoded[0][0], 0.1, places=3)
            self.assertEqual(decoded[1][1], f1)

            apng2 = r1 / 'landing_anim.png'
            png.save_apng(str(apng2), w, h, [solid((10, 12, 16)), box(32, 18, 14, (255, 255, 255))], delay_num=1, delay_den=10)

            # 2. Panel deduplication + 320x180 default contact sheet
            dup_panels = [
                ('t=0.00s', 'START', f0, w, h),
                ('t=0.10s', '', f0, w, h),       # identical -> dropped
                ('t=0.20s', '', f0, w, h),       # identical -> dropped
                ('t=0.30s', 'PEAK', f1, w, h),
                ('t=0.40s', '', f1, w, h),       # identical -> dropped
                ('t=0.50s', '', f2, w, h),
                ('t=0.60s', '', f2, w, h),       # identical -> dropped
                ('t=0.70s', 'END', f2, w, h),    # identical -> dropped
            ]
            kept, dropped = visual.dedup_panels(dup_panels)
            self.assertEqual(len(kept), 3)
            self.assertEqual(dropped, 5)
            sheet1 = r1 / 'start_sheet.png'
            effect.build_sheet(sheet1, 'start', 'summary', dup_panels, [])
            sw, sh, _ = png.load(str(sheet1))
            # 4 cols * 320 + 5*4 = 1300; dedup reduced 8 panels (2 rows) to 3 panels (1 row) -> 54 + 184 + 4 = 242
            self.assertEqual(sw, 1300)
            self.assertEqual(sh, 242)

            # 3. Round manifest + short index + --round / --panel arg parsing
            opts = effect._parse_film_args(['--do', 'wait 1', '--round', 'r1', '--panel', '320x180'])
            self.assertEqual(opts['round'], 'r1')
            self.assertEqual(opts['panel'], (320, 180))

            visual.record_view(r1, {
                'name': 'start', 'file_stem': 'start', 'sheet': 'start_sheet.png',
                'anim': 'start_anim.png', 'still': None,
                'times': {'start': 0.0, 'peak': 0.1, 'end': 0.2, 'moments': [0.0, 0.1, 0.2]},
                'settings': {'gfx': 'low', 'duration': 0.3}, 'summary': 'start ok',
            }, commit='abc1234', update_parent_index=True)
            visual.record_view(r1, {
                'name': 'landing', 'file_stem': 'landing', 'sheet': None,
                'anim': 'landing_anim.png', 'still': None,
                'times': {'start': 0.0, 'peak': 0.1, 'end': 0.1, 'moments': [0.0, 0.1]},
                'settings': {'gfx': 'low', 'duration': 0.2}, 'summary': 'landing ok',
            }, commit='abc1234', update_parent_index=True)
            # Twins X and X_off share one crop box, whichever was filmed first, at the same frame size
            visual.record_view(r1, {
                'name': 'glow', 'file_stem': 'glow', 'sheet': None, 'anim': None, 'still': None,
                'times': {}, 'settings': {'width': 960, 'height': 540}, 'summary': 'glow ok', 'crop': [100, 50, 480, 270],
            }, commit='abc1234')
            self.assertEqual(effect._twin_crop(r1, 'glow_off', 960, 540, (0, 0, 960, 540)), (100, 50, 480, 270))
            self.assertEqual(effect._twin_crop(r1, 'glow_off', 1280, 720, (0, 0, 1280, 720)), (0, 0, 1280, 720))
            self.assertEqual(effect._twin_crop(r1, 'start_off', 960, 540, (1, 2, 3, 4)), (0, 0, 960, 540))
            self.assertEqual(effect._twin_crop(r1, 'start', 960, 540, (1, 2, 3, 4)), (1, 2, 3, 4))
            self.assertEqual(effect._twin_crop(None, 'glow_off', 960, 540, (1, 2, 3, 4)), (1, 2, 3, 4))
            visual.record_view(r1, {
                'name': 'glow_off', 'file_stem': 'glow_off', 'sheet': None, 'anim': None, 'still': None,
                'times': {}, 'settings': {'width': 960, 'height': 540}, 'summary': 'glow_off ok', 'crop': [100, 50, 480, 270],
            }, commit='abc1234')
            self.assertEqual(effect._twin_crop(r1, 'glow', 960, 540, (0, 0, 960, 540)), (100, 50, 480, 270))
            m = visual.load_manifest(r1)
            for twin in ('glow', 'glow_off'):
                m['views'].pop(twin)
            (r1 / 'manifest.json').write_text(json.dumps(m, indent=2) + '\n', encoding='utf-8')
            manifest = visual.load_manifest(r1)
            self.assertEqual(manifest['commit'], 'abc1234')
            self.assertEqual(sorted(manifest['views'].keys()), ['landing', 'start'])
            idx_text = (base / 'index.md').read_text(encoding='utf-8')
            self.assertIn('`r1`', idx_text)
            self.assertIn('`abc1234`', idx_text)

            # 4. Overview contact sheet (peak and custom --at)
            code, out = setk('effect', 'overview', str(r1))
            self.assertEqual(code, 0, out)
            ov = r1 / 'overview.png'
            self.assertTrue(ov.is_file())
            ow, oh, _ = png.load(str(ov))
            # 2 views -> 2 cols * 320 + 3*4 = 652
            self.assertEqual(ow, 652)
            self.assertGreater(oh, 180)
            ov_at = r1 / 'overview_at.png'
            code, out = setk('effect', 'overview', str(r1), '--at', 'start=0.2,landing=0.0', '--out', str(ov_at))
            self.assertEqual(code, 0, out)
            self.assertTrue(ov_at.is_file())

            # 5. Plain-file brief: write, read back, and replace with --clear
            code, out = setk(
                'effect', 'brief', str(r1),
                '--add', 'start, t=0.1s: dark disc twice ship size hides ship',
                '--add', 'landing, t=0.1s: bright white flash lights up ship',
            )
            self.assertEqual(code, 0, out)
            self.assertIn('2 lines', out)
            self.assertTrue((r1 / 'brief.md').is_file())
            code, out = setk('effect', 'brief', str(r1))
            self.assertEqual(code, 0, out)
            self.assertIn('dark disc twice ship size hides ship', out)
            self.assertIn('brief.md', (base / 'index.md').read_text(encoding='utf-8'))

            # 6. Review page: encoder detection + HTML + MP4 output + missing encoder error
            with patch.object(visual.subprocess, 'run', side_effect=FileNotFoundError()):
                with self.assertRaises(visual.Fail) as ctx_err:
                    visual.find_h264_encoder('nonexistent_ffmpeg')
                self.assertIn('ffmpeg not found', str(ctx_err.exception))

            fake_res = SimpleNamespace(returncode=0, stdout=' V..... vp9  VP9\n', stderr='')
            with patch.object(visual.subprocess, 'run', return_value=fake_res):
                with self.assertRaises(visual.Fail) as ctx_err:
                    visual.find_h264_encoder()
                self.assertIn('no H.264 encoder', str(ctx_err.exception))

            code, out = setk('effect', 'page', str(r1))
            self.assertEqual(code, 0, out)
            page_dir = r1 / 'page'
            self.assertTrue((page_dir / 'index.html').is_file())
            self.assertTrue((page_dir / 'start.mp4').is_file())
            self.assertTrue((page_dir / 'landing.mp4').is_file())
            self.assertTrue((page_dir / 'overview.png').is_file())
            html_out = (page_dir / 'index.html').read_text(encoding='utf-8')
            self.assertIn('start.mp4', html_out)
            self.assertIn('landing.mp4', html_out)

            # 7. Help text and setk how rules (blind review guidance, APNG warning, per-round report, board)
            code, help_out = setk('effect', 'help')
            self.assertEqual(code, 0, help_out)
            self.assertIn('blind review', help_out.lower())
            self.assertIn('apng', help_out.lower())
            self.assertIn('report.md', help_out)
            self.assertIn('setk effect board', help_out)
            self.assertIn('--image', help_out)
            code, how_out = setk('how', 'blind', 'review')
            self.assertEqual(code, 0, how_out)
            self.assertIn('second agent', how_out.lower())

    def test_reference_board_with_candidates_and_user_images(self):
        from setkit import effect, particles, png, visual

        with tempfile.TemporaryDirectory() as td:
            td = Path(td)
            bdir = td / 'myboard'
            w, h = 64, 36
            img_a = bytes((30, 80, 140)) * (w * h)
            img_b = bytes((180, 90, 40)) * (w * h)
            ref_img = td / 'user_ref.png'
            png.save(str(ref_img), w, h, bytes((90, 160, 90)) * (w * h))

            film_calls = []

            def fake_film(argv):
                film_calls.append(list(argv))
                eff_name = argv[0]
                out_dir = Path(argv[argv.index('--out') + 1])
                out_dir.mkdir(parents=True, exist_ok=True)
                still_p = out_dir / (eff_name + '_still.png')
                png.save(str(still_p), w, h, img_a if eff_name == 'Smoke_A' else img_b)
                visual.record_view(out_dir, {
                    'name': eff_name, 'file_stem': eff_name, 'sheet': None,
                    'anim': None, 'still': still_p.name,
                    'times': {'start': 0.0, 'peak': 0.5, 'end': 2.0, 'moments': [0.0, 0.5]},
                    'settings': {'gfx': 'normal', 'duration': 2.0, 'effect': eff_name},
                    'summary': '%s (normal, 2.5m block): start=0.00s peak=0.50s end=2.00s size=1.5x2.0m' % eff_name,
                }, commit='deadbeef')
                return 0

            fake_index = [
                {'name': 'Smoke_A', 'source': 'game', 'emitters': 2, 'lights': 0, 'loop': True,
                 'duration': 0.0, 'max_life': 2.0, 'extent': 2.4, 'size_tag': 'medium',
                 'colors': ['grey', 'white'], 'bright': False, 'lit': True, 'shapes': ['cloud', 'rising']},
                {'name': 'Heat_B', 'source': 'game', 'emitters': 1, 'lights': 1, 'loop': False,
                 'duration': 1.5, 'max_life': 1.5, 'extent': 1.2, 'size_tag': 'small',
                 'colors': ['orange'], 'bright': True, 'lit': False, 'shapes': ['stream']},
            ]

            with patch.object(effect, 'film', side_effect=fake_film), \
                 patch.object(particles, 'load_effect_index', return_value=fake_index):
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = effect.main(['board', str(bdir), 'Smoke_A', 'Heat_B', '--out', str(bdir)])
                self.assertEqual(rc, 0, buf.getvalue())
                self.assertIn('2 candidates, 0 reference images', buf.getvalue())

            # First candidate kept the game running; last candidate stopped it
            self.assertEqual(len(film_calls), 2)
            self.assertIn('--still', film_calls[0])
            self.assertIn('--keep', film_calls[0])
            self.assertIn('--still', film_calls[1])
            self.assertNotIn('--keep', film_calls[1])

            # Page built in-place (--out == bdir) without SameFileError, with metadata + placeholder
            html1 = (bdir / 'index.html').read_text(encoding='utf-8')
            self.assertIn('Smoke_A', html1)
            self.assertIn('Heat_B', html1)
            self.assertIn('grey/white lit; cloud, rising (2 emitters)', html1)
            self.assertIn('~2.4m (medium)', html1)
            self.assertIn('1.5s once', html1)
            self.assertIn('--image', html1)
            self.assertTrue((bdir / 'overview.png').is_file())

            # Adding a user reference image later does not re-film and shows it on the board
            with patch.object(effect, 'film', side_effect=AssertionError('should not film')):
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = effect.main(['board', str(bdir), '--image', str(ref_img), '--out', str(bdir)])
                self.assertEqual(rc, 0, buf.getvalue())
                self.assertIn('2 candidates, 1 reference images', buf.getvalue())

            html2 = (bdir / 'index.html').read_text(encoding='utf-8')
            self.assertIn('refs/user_ref.png', html2)
            self.assertTrue((bdir / 'refs/user_ref.png').is_file())


class How(unittest.TestCase):
    QUERIES = [
        ('review visuals', 'LOOKS'),
        ('cleanup', 'LIVE OPTIONS'),
        ('interrupted', 'LIVE OPTIONS'),
        ('restore', 'LIVE OPTIONS'),
        ('flaky', 'FLAKY'),
        ('worktree', 'SETK.INI'),
        ('film a jump', 'EFFECT'),
        ('multiplayer', 'JOINED PLAYERS'),
        ('joined players', 'JOINED PLAYERS'),
        ('save and load', 'SAVING, RELOAD, PERSISTENCE'),
        ('particles', 'EFFECT'),
        ('make an effect', 'EFFECT'),
        ('particle effect for a mod', 'EFFECT'),
        ('new effect', 'EFFECT'),
        ('reference board', 'EFFECT'),
        ('sound', 'SOUND'),
        ('terminal action', 'TERMINAL CONTROLS'),
        ('programmable block', 'PROGRAMMABLE BLOCK'),
        ('whitelist', 'WHITELIST'),
        ('decompile', 'SETK DECOMPILE'),
        ('settings', 'SETK.INI'),
        ('publish', 'SETK PUBLISH'),
        ('game update', 'GAME UPDATES'),
        ('physics forces', 'GRID PHYSICS'),
        ('screenshot', 'LOOKS'),
        ('visual review', 'LOOKS'),
        ('performance', 'COST'),
        ('profile', 'COST'),
        ('custom command', "COMMANDS OF A MOD'S OWN"),
        ('unit test', 'UNIT TESTS'),
        ('fake game', 'FAKEGAME'),
        ('distortion', 'DISTORTION'),
        ('dedicated server', 'JOINED PLAYERS'),
        ('mod storage', 'MOD STORAGE COMPONENT'),
        ('block damage', 'BLOCK DAMAGE'),
    ]

    def run_how(self, *args):
        from setkit import how
        buf = io.StringIO()
        with redirect_stdout(buf):
            code = how.main(list(args))
        return code, buf.getvalue()

    def test_ranking_regression(self):
        for query, expected_prefix in self.QUERIES:
            with self.subTest(query=query):
                code, out = self.run_how(*query.split())
                self.assertEqual(code, 0, f'setk how {query} failed: {out}')
                first = out.splitlines()[0]
                self.assertTrue(first.startswith(expected_prefix),
                                f'setk how {query!r}: expected {expected_prefix!r}, got {first!r}')

    def test_long_sections_capped_and_all_prints_rest(self):
        code, short_out = self.run_how('distortion')
        self.assertEqual(code, 0, short_out)
        short_lines = short_out.splitlines()
        self.assertLessEqual(len(short_lines), 18, short_out)
        self.assertIn('setk how distortion --all', short_lines[-1])

        code, full_out = self.run_how('distortion', '--all')
        self.assertEqual(code, 0, full_out)
        self.assertGreater(len(full_out.splitlines()), 40)
        self.assertNotIn('--all', full_out.splitlines()[-1])

        code, p_short = self.run_how('particles')
        self.assertEqual(code, 0, p_short)
        self.assertLessEqual(len(p_short.splitlines()), 18, p_short)
        self.assertIn('setk effect board', p_short)
        self.assertIn('setk how effect --all', p_short.splitlines()[-1])
        self.assertNotIn('PARTICLES, PLAY', p_short)

        code, p_full = self.run_how('particles', '--all')
        self.assertEqual(code, 0, p_full)
        self.assertIn('Command reference:', p_full)
        self.assertIn('setk effect copy', p_full)

    def test_duplicate_feature_rows_suppressed(self):
        code, out = self.run_how('distortion')
        self.assertEqual(code, 0, out)
        self.assertEqual(out.count('DISTORTION, REFRACTION'), 1, out)

        code, out = self.run_how('multiplayer')
        self.assertEqual(code, 0, out)
        self.assertNotIn('MULTIPLAYER, JOINED PLAYER', out)


class Decompile(unittest.TestCase):
    SAMPLE = '''using System;

namespace Demo.Game;

[MyAttr(new Type[]
{
	typeof(string)
})]
public class SampleBlock : BaseBlock
{
	private int m_count = 0;

	public bool Active { get; set; }

	[MyMethodAttr(new int[] { 1, 2 })]
	public void Add(int a)
	{
		if (a > 0)
		{
			string s = "} not a brace";
			m_count += a;
		}
	}

	public void Add(int a, int b)
	{
		m_count += a + b;
	}

	void IBase.Open()
	{
		Active = true;
	}

	public SampleBlock()
	{
	}
}
'''

    def test_parse_members_and_cli(self):
        from setkit import decompile
        members = decompile.parse_members(self.SAMPLE, 'Demo.Game.SampleBlock')
        by_name = [m['names'][0] for m in members]
        self.assertIn('m_count', by_name)
        self.assertIn('Active', by_name)
        self.assertEqual(sum(1 for m in members if 'Add' in m['names']), 2)
        self.assertTrue(any('Open' in m['names'] for m in members))
        self.assertTrue(any('.ctor' in m['names'] for m in members))

        with tempfile.TemporaryDirectory() as td:
            cached = Path(td) / 'Demo.Game.SampleBlock.cs'
            cached.write_text(self.SAMPLE, encoding='utf-8')
            with patch.object(decompile, 'decompile_type', return_value=cached):
                buf = io.StringIO()
                with redirect_stdout(buf):
                    code = decompile.main(['Demo.Game.SampleBlock::'])
                self.assertEqual(code, 0)
                listing = buf.getvalue()
                self.assertIn(str(cached), listing)
                self.assertIn('public void Add(int a)', listing)
                self.assertIn('public void Add(int a, int b)', listing)
                self.assertIn('6 members in Demo.Game.SampleBlock', listing)

                buf = io.StringIO()
                with redirect_stdout(buf):
                    code = decompile.main(['Demo.Game.SampleBlock::Add'])
                self.assertEqual(code, 0)
                out = buf.getvalue()
                self.assertEqual(out.count('// ' + str(cached) + ':'), 2, out)
                self.assertIn('public void Add(int a)', out)
                self.assertIn('public void Add(int a, int b)', out)
                self.assertNotIn('Active', out)

                buf = io.StringIO()
                with redirect_stdout(buf):
                    code = decompile.main(['Demo.Game.SampleBlock::Open'])
                self.assertEqual(code, 0)
                self.assertIn('void IBase.Open()', buf.getvalue())

                with self.assertRaisesRegex(decompile.Fail, "no member 'Missing'"):
                    decompile.main(['Demo.Game.SampleBlock::Missing'])

    def test_parse_enum(self):
        from setkit import decompile
        src = 'namespace Demo;\npublic enum Mode\n{\n\tOff = 0,\n\tOn = 1\n}\n'
        members = decompile.parse_members(src, 'Demo.Mode')
        self.assertEqual([m['names'][0] for m in members], ['Off', 'On'])


class _FakeGame:
    def __init__(self):
        self._running = True

    def running(self):
        return self._running


class _FakeLive:
    def __init__(self, root, *, offline=True):
        self.ctx = Context(root)
        self.ctx.need_mod()
        self.game = _FakeGame()
        self.mode = 'offline'
        self.which = 'local'
        self.workshop_id = ''
        self.changed = self.ctx.state / 'changed'
        self._offline = offline

    def need_own_world(self): pass
    def expect_players(self, text): pass
    def outdated(self): return False
    def build_world(self): pass
    def up(self): self.game._running = True
    def stop(self): self.game._running = False
    def reload_session(self): pass
    def players(self): return []
    def new_faults(self): return []
    def wrote(self): return False
    def bridge_storage(self): return self.ctx.state / 'bridge'


class TestRunner(unittest.TestCase):
    def _make_mod(self, root, scen_dict):
        root.mkdir(parents=True, exist_ok=True)
        (root / 'setk.ini').write_text('[mod]\nname = RunnerTest\n', encoding='utf-8')
        sdir = root / 'tests' / 'live' / 'scenarios'
        sdir.mkdir(parents=True, exist_ok=True)
        for name, text in scen_dict.items():
            (sdir / (name + '.txt')).write_text(text, encoding='utf-8')
        return root

    def _run_scenarios(self, root, argv, outcomes, *, offline=True):
        """Run scenarios.main with a mocked Control.send driven by outcomes[scenario_stem] queue."""
        from setkit import control as ctrl_mod, sim as sim_mod
        live = _FakeLive(root, offline=offline)
        calls = {}

        def fake_play(lv, file):
            seq = outcomes[file.stem]
            idx = calls.get(file.stem, 0)
            calls[file.stem] = idx + 1
            spec = seq[min(idx, len(seq) - 1)]
            if spec == 'pass':
                return 1, []
            return 0, ['FAIL %s line 2: %s' % (file.stem, spec)]

        buf = io.StringIO()
        orig_isinstance = isinstance
        with patch.object(scenarios, 'play', side_effect=fake_play), \
             patch.object(ctrl_mod.Control, 'send', return_value=[('ok', 1, '')]), \
             patch.object(sim_mod, 'needs_game', return_value=''), \
             patch.object(sim_mod, 'needs_engine', return_value=False), \
             redirect_stdout(buf):
            if offline:
                live.__class__ = type('_FakeSim', (_FakeLive, sim_mod.Sim), {})
            code = scenarios.main(live, argv)
        return code, buf.getvalue(), calls

    def test_known_defects_and_failure_names(self):
        with tempfile.TemporaryDirectory() as td:
            mod = self._make_mod(Path(td) / 'mod', {
                'buggy': '# known defect: thrust cap off by one\nexpect a b=1\n',
                'fixed': '# known defect: old bug\nexpect a b=1\n',
                'broken': 'expect a b=1\n',
                'good': 'expect a b=1\n',
            })
            # Known defect fails as written -> passes quietly, no rerun
            code, out, calls = self._run_scenarios(mod, ['buggy'], {'buggy': ['b is 2']})
            self.assertEqual(code, 0, out)
            self.assertIn('known defect buggy: thrust cap off by one', out)
            self.assertEqual(calls['buggy'], 1)

            # Known defect unexpectedly passes -> fails and tells you to remove the line
            code, out, calls = self._run_scenarios(mod, ['fixed'], {'fixed': ['pass']})
            self.assertEqual(code, 1, out)
            self.assertIn('fixed passes now: the defect is fixed, remove the known defect line', out)
            self.assertEqual(calls['fixed'], 1)

            # Real failure: fails once (no automatic rerun) with scenario name + line
            code, out, calls = self._run_scenarios(mod, ['broken', 'good'], {'broken': ['b is 2'], 'good': ['pass']})
            self.assertEqual(code, 1, out)
            self.assertEqual(calls['broken'], 1)
            self.assertIn('FAIL broken line 2: b is 2', out)
            self.assertNotIn('FLAKY', out)

            # Live mode (offline=False) supports known defect identically
            code, out, calls = self._run_scenarios(mod, ['buggy'], {'buggy': ['b is 2']}, offline=False)
            self.assertEqual(code, 0, out)
            self.assertIn('known defect buggy: thrust cap off by one', out)

    def test_repeat_and_flaky(self):
        with tempfile.TemporaryDirectory() as td:
            mod = self._make_mod(Path(td) / 'mod', {
                'flaky_one': 'expect a b=1\n',
                'solid': 'expect a b=1\n',
                'always_bad': 'expect a b=1\n',
            })
            # --repeat 3: solid passes 3/3, flaky passes 2/3 (labelled FLAKY), always_bad passes 0/3 (labelled FAIL)
            code, out, calls = self._run_scenarios(mod, ['--repeat', '3', 'solid'], {'solid': ['pass', 'pass', 'pass']})
            self.assertEqual(code, 0, out)
            self.assertEqual(calls['solid'], 3)
            self.assertIn('3/3 passed', out)

            code, out, calls = self._run_scenarios(mod, ['--repeat=3', 'flaky_one'], {'flaky_one': ['pass', 'b is 0', 'pass']})
            self.assertEqual(code, 1, out)
            self.assertEqual(calls['flaky_one'], 3)
            self.assertIn('FLAKY flaky_one: 2/3 passed', out)
            self.assertIn('FAIL flaky_one line 2: b is 0', out)

            code, out, calls = self._run_scenarios(mod, ['--repeat', '2', 'always_bad'], {'always_bad': ['b is 0', 'b is 0']})
            self.assertEqual(code, 1, out)
            self.assertEqual(calls['always_bad'], 2)
            self.assertIn('FAIL always_bad: 0/2 passed', out)
            self.assertNotIn('FLAKY', out)

            # --repeat validation
            from setkit.common import Fail
            with self.assertRaises(Fail):
                scenarios.parse_args(['--repeat', '0'])
            with self.assertRaises(Fail):
                scenarios.parse_args(['--repeat', 'abc'])

    def test_changed(self):
        with tempfile.TemporaryDirectory() as td:
            mod = self._make_mod(Path(td) / 'mod', {
                'alpha': 'expect a b=1\n',
                'beta': 'expect a b=1\n',
            })
            git = lambda *a: subprocess.run(['git', *a], cwd=str(mod), check=True, capture_output=True, text=True)
            git('init', '-b', 'main')
            git('config', 'user.email', 'test@example.com')
            git('config', 'user.name', 'Test')
            git('add', '.')
            git('commit', '-m', 'init')

            # Feature branch with one modified and one added scenario
            git('checkout', '-b', 'feat')
            (mod / 'tests/live/scenarios/alpha.txt').write_text('expect a b=2\n', encoding='utf-8')
            (mod / 'tests/live/scenarios/gamma.txt').write_text('expect a b=3\n', encoding='utf-8')

            # --changed runs only alpha and gamma, skips beta and says it is not a full run
            code, out, calls = self._run_scenarios(mod, ['--changed'], {'alpha': ['pass'], 'beta': ['pass'], 'gamma': ['pass']})
            self.assertEqual(code, 0, out)
            self.assertEqual(set(calls), {'alpha', 'gamma'})
            self.assertIn('1 unchanged scenarios skipped', out)
            self.assertIn('not a full run', out)

            # Commit on feat, then back on main with no changed scenarios -> 0 changed scenarios, says not a full run
            git('add', '.')
            git('commit', '-m', 'feat')
            git('checkout', 'main')
            code, out, calls = self._run_scenarios(mod, ['--changed'], {'alpha': ['pass'], 'beta': ['pass']})
            self.assertEqual(code, 0, out)
            self.assertEqual(calls, {})
            self.assertIn('0 changed scenarios (2 skipped; --changed is not a full run)', out)

    def test_help_every_command_and_subcommand(self):
        from setkit import main as main_mod, sim as sim_mod
        targets = [[cmd] for cmd in sorted(main_mod.COMMANDS)]
        targets += [['sim', sub] for sub in (*sim_mod.COMMANDS, 'do')]
        targets += [['live', sub] for sub in ('up', 'down', 'reload', 'world', 'deploy', 'errors', 'log', 'shot', 'say', 'key', 'click', 'status', 'watch', 'test', 'do')]
        targets += [['effect', sub] for sub in ('find', 'show', 'copy', 'sprites', 'distort', 'film')]
        targets += [['workshop', 'comments']]
        for parts in targets:
            for flag in ('--help', '-h'):
                with self.subTest(cmd=' '.join(parts + [flag])):
                    buf = io.StringIO()
                    try:
                        with redirect_stdout(buf):
                            code = main_mod.main(parts + [flag])
                    except SystemExit as e:
                        code = e.code if isinstance(e.code, int) else 0
                    out = buf.getvalue()
                    self.assertEqual(code, 0, '%s %s exited %d: %s' % (' '.join(parts), flag, code, out))
                    self.assertTrue(out.strip(), '%s %s printed nothing' % (' '.join(parts), flag))
                    self.assertNotIn('unknown option', out.lower(), out)
        # Also verify the CLI entry point end-to-end on the previously broken subcommand
        code, out = setk('effect', 'film', '--help')
        self.assertEqual(code, 0, out)
        self.assertIn('film', out)

    def test_client_move_sync_control(self):
        from setkit import control as ctrl_mod
        # parts() splits right after 'move client ...'
        chunked = list(ctrl_mod.parts(['build a LargeBlockBatteryBlock', 'move client a+0,3,3', 'expect a exists=true']))
        self.assertEqual(len(chunked), 2)
        self.assertEqual(chunked[0][2], ['build a LargeBlockBatteryBlock', 'move client a+0,3,3'])
        self.assertEqual(chunked[1][2], ['expect a exists=true'])

        # Control.run fails cleanly when server and client never agree on position
        with tempfile.TemporaryDirectory() as td:
            live = _FakeLive(self._make_mod(Path(td) / 'mod', {}))
            live.player = lambda n: live
            ctrl = ctrl_mod.Control(live)
            def fake_send(lines, first=1, player=0):
                cmd = lines[0]
                if cmd.startswith('move client'):
                    return [('ok', first, '')]
                if cmd == 'get client pos':
                    return [('say', first, 'pos=10,20,30')]
                if cmd.startswith('until player distance:'):
                    return [('err', first, 'timed out')]
                if cmd == 'get player pos':
                    return [('say', first, 'pos=0,0,0')]
                return [('ok', first, '')]
            with patch.object(ctrl, 'send', side_effect=fake_send):
                res = ctrl.run(['move client 10,20,30', 'client expect player exists=true'])
            self.assertEqual(res[-1][0], 'err')
            self.assertEqual(res[-1][1], 1)
            self.assertIn('server and client never agreed on position after move', res[-1][2])
            self.assertIn('10,20,30', res[-1][2])
            self.assertIn('0,0,0', res[-1][2])

        # hold keeps keys and buttons down across commands; the end of the run lets go, even after a failure
        class Hands(game.Game):
            def __init__(self, broken=()):
                self.calls, self.broken = [], broken
            def size(self): return 1000, 500
            def hold_one(self, name, down, x=None, y=None):
                self.calls.append((name, down, x, y))
                if name in self.broken and not down:
                    raise game.Fail('Windows refused the input')
            def let_go(self): self.calls.append('back')
        with tempfile.TemporaryDirectory() as td:
            live = _FakeLive(self._make_mod(Path(td) / 'mod', {}))
            live.game = hands = Hands()
            ctrl = ctrl_mod.Control(live)
            with patch.object(ctrl, 'send', return_value=[('err', 3, 'no answer')]):
                res = ctrl.run(['hold mouse3', 'hold shift+mouse2 50% 10%', 'expect player lock=wall', 'release mouse3'])
            self.assertEqual(hands.calls, [('mouse3', True, None, None), ('shift', True, 500, 50), ('mouse2', True, 500, 50),
                                           ('mouse2', False, None, None), ('shift', False, None, None), ('mouse3', False, None, None), 'back'])
            self.assertEqual(hands.held, ())
            # a release naming something not held lets go of nothing, and the end of the run still gives the window back
            hands.calls = []
            res = ctrl.run(['hold mouse3', 'release mouse3+mouse1'])
            self.assertEqual(hands.calls, [('mouse3', True, None, None), ('mouse3', False, None, None), 'back'])
            self.assertEqual(res[-1][:2], ('err', 2))
            self.assertIn('mouse1 is not held (held: mouse3)', res[-1][2])
            hands.calls = []
            res = ctrl.run(['hold mouse3', 'release mouse3', 'release mouse1'])
            self.assertEqual(hands.calls, [('mouse3', True, None, None), ('mouse3', False, None, None), 'back', 'back'])
            self.assertIn('mouse1 is not held', res[-1][2])
            res = ctrl.run(['hold mouse3 50%'])
            self.assertIn('a place needs both', res[-1][2])
            # key and click on what is held are refused: in the game they would let go of it
            res = ctrl.run(['hold shift+mouse2', 'key shift+t'])
            self.assertIn('shift is held: release it first', res[1][2])
            res = ctrl.run(['hold mouse2', 'click 50% 50% 2'])
            self.assertIn('mouse2 is held', res[1][2])
            self.assertEqual(hands.held, ())
            # one that will not let go does not keep the others down, nor the window in front
            live.game = hands = Hands(broken=('shift',))
            res = ctrl.run(['hold mouse3+shift+mouse2'])
            self.assertEqual([c for c in hands.calls if c == 'back' or not c[1]],
                             [('mouse2', False, None, None), ('shift', False, None, None), ('mouse3', False, None, None), 'back'])
            self.assertEqual(hands.held, ())
            self.assertIn('could not let go: Windows refused the input', res[-1][2])

        # the engine: a release it does not take in time fails instead of waiting for ever; a player who left holds nothing
        from setkit import sim as sim_mod
        with tempfile.TemporaryDirectory() as td:
            engine = object.__new__(sim_mod.Engine)
            engine.roaming, engine.player = Path(td), ''
            with patch.object(sim_mod.Engine, 'running', return_value=True), patch.object(sim_mod.Engine, 'mode', return_value='offline'):
                started = time.time()
                with self.assertRaises(game.Fail) as caught:
                    engine.use('release mouse3 960 540', 0.3)
                self.assertLess(time.time() - started, 5)
                self.assertIn('did not take', str(caught.exception))
                self.assertFalse((Path(td) / 'input.txt').exists())
                engine.player = 'client'
                engine.hold_one('mouse3', False)
                self.assertFalse((Path(td) / 'input.txt').exists())

        # Windows: Ctrl+C while the game takes a held button sends it back up, so Windows does not keep it down
        if os.name == 'nt':
            from contextlib import contextmanager
            from setkit import game_windows as gw
            win = object.__new__(gw.WindowsGame)
            sent = []

            @contextmanager
            def front(keep=False):
                yield 1
            with patch.object(gw, 'mouse', side_effect=sent.append), patch.object(win, 'focused', front), \
                    patch.object(win, 'client', return_value=(960, 540)), patch.object(win, '_point'), \
                    patch.object(gw.time, 'sleep', side_effect=KeyboardInterrupt), patch.object(win, 'let_go'):
                with self.assertRaises(KeyboardInterrupt):
                    win.hold('mouse3')
            self.assertEqual(sent, list(gw.BUTTONS[3]))
            self.assertEqual(win.held, ())

            # the first hold keeps the game in front: behind another window the game lets go of the button
            win = object.__new__(gw.WindowsGame)
            with patch.object(gw, 'mouse'), patch.object(win, '_take', return_value=1), \
                    patch.object(win, 'client', return_value=(960, 540)), patch.object(win, '_point'), \
                    patch.object(gw.time, 'sleep'), patch.object(win, '_give_back') as give_back:
                win.hold('mouse3')
                self.assertFalse(give_back.called)
                win.release()
                self.assertTrue(give_back.called)

        # report() with scenario formats both fail and err as FAIL <scenario> line N: ...
        lines = ctrl_mod.report([('fail', 3, 'charge is 0'), ('err', 7, 'timed out')], True, scenario='power')
        self.assertEqual(lines, ['FAIL power line 3: charge is 0', 'FAIL power line 7: timed out'])


if __name__ == '__main__':
    unittest.main()
