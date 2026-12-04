"""Offline CLI scenarios for the kit itself."""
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
from unittest.mock import patch

KIT = Path(__file__).resolve().parents[2]
sys.dont_write_bytecode = True
sys.path.insert(0, str(KIT))
from setkit import scenarios, version, workshop, workshop_posts
from setkit.common import Context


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

            code, out = setk('version', SETK_BIN64=str(newer))
            self.assertEqual(code, 0, out)
            self.assertEqual(len(out.splitlines()), 2, out)
            self.assertIn('1.299.001', out)
            self.assertIn(version.GAME_VERSION, out)
            self.assertIn('git pull', out)

            _, doctor = setk('doctor', SETK_BIN64=str(newer))
            self.assertIn('warn  game version', doctor)
            self.assertIn('1.299.001', doctor)

            _, guide = setk('guide', SETK_BIN64=str(newer))
            self.assertIn('1.299.001', guide.splitlines()[0])

            code, out = setk('version', SETK_BIN64=str(older))
            self.assertEqual(code, 0, out)
            self.assertEqual(len(out.splitlines()), 2, out)
            self.assertIn('1.200.001', out)
            self.assertIn('older', out)
            _, doctor = setk('doctor', SETK_BIN64=str(older))
            self.assertIn('warn  game version', doctor)
            self.assertIn('1.200.001', doctor)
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
            code, out = setk('test', '--dummy', cwd=mod, SETK_BIN64=str(newer))
            self.assertEqual(code, 0, out)
            self.assertIn('1.299.001', out.splitlines()[0])
            code, out = setk('test', '--dummy', cwd=mod, SETK_BIN64=str(older))
            self.assertEqual(code, 0, out)
            self.assertNotIn('1.200.001', out)

            buf = io.StringIO()
            fake_live = type('L', (), {'ctx': type('C', (), {'bin64': str(newer)})()})()
            with redirect_stdout(buf):
                with self.assertRaises(AttributeError):
                    scenarios.main(fake_live, [])
            self.assertIn('1.299.001', buf.getvalue().splitlines()[0])


class Report(unittest.TestCase):
    def test_report(self):
        _, guide = setk('guide')
        self.assertIn('setk how report', guide)
        code, out = setk('how', 'report')
        self.assertEqual(code, 0, out)
        self.assertIn('gh issue list --repo Gauge/SETestKit', out)
        self.assertIn('gh issue create --repo Gauge/SETestKit', out)
        self.assertIn('Post only with their approval.', out)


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


class Search(unittest.TestCase):
    def test_names_and_limits(self):
        code, out = setk('search', 'MY CUBE', 'grid', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(len(out.splitlines()), 2, out)
        self.assertIn('type Sandbox.Game.Entities.MyCubeGrid\n', out)
        self.assertRegex(out, r'\d+ matches \(showing 1, .*--all\)')
        code, out = setk('search', 'MyCubeGrid::AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::AddBlock\n', out)
        self.assertEqual(out.splitlines()[-1], f'{len(out.splitlines()) - 1} matches')

    def test_exact_member_comes_before_types(self):
        code, out = setk('search', 'GridSize', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertRegex(out.splitlines()[0], r'::GridSize$')

    def test_member_uses(self):
        code, out = setk('search', 'uses', 'MyCubeGrid.AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::BuildBlock\n', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::GridSize', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Engine.Utils.MyThirdPersonSpectator::Update\n', out)

    def test_inherited_member_uses(self):
        code, out = setk('search', 'uses', 'MyDoor.UpdateAfterSimulation', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyParallelEntityUpdateOrchestrator::UpdateAfterSimulation\n', out)
        self.assertIn('VRage.Game.Entity.MyEntity', out.splitlines()[-1])
        code, out = setk('search', 'uses', 'Sandbox.ModAPI.IMyDoor.OpenDoor')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyDoor::Sandbox.ModAPI.Ingame.IMyDoor.OpenDoor\n', out)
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
        self.assertIn('field Sandbox.Definitions.MySpawnGroupDefinition::OnSpawnGroupGridsCreated\n', out)

    def test_descendants(self):
        code, out = setk('search', 'derives', 'Sandbox.ModAPI.IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightDoorGeneric\n', out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor\n', out)
        self.assertNotIn('type Sandbox.ModAPI.IMyDoor\n', out)
        code, out = setk('search', 'derives', 'MyAirtightDoorGeneric', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor\n', out)

    def test_descendant_aliases(self):
        code, out = setk('search', 'derives', 'IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('for Sandbox.ModAPI.IMyDoor, Sandbox.ModAPI.Ingame.IMyDoor', out.splitlines()[-1])
        self.assertIn('type Sandbox.Game.Entities.MyDoor\n', out)
        for alias in ('implements', 'inherits'):
            self.assertEqual(setk('search', alias, 'IMyDoor', '--all'), (code, out))

    def test_types_before_members(self):
        code, out = setk('search', 'safe', 'zone')
        self.assertEqual(code, 0, out)
        answers = out.splitlines()[:-1]
        self.assertIn('type Sandbox.Game.Entities.MySafeZone', answers)
        self.assertTrue(all(line.startswith('type ') for line in answers), out)

    def test_accessors_hidden(self):
        for name, kind, prefixes in (('GridSize', 'property', ('get_', 'set_')),
                                     ('OnBlockAdded', 'event', ('add_', 'remove_'))):
            code, out = setk('search', 'Sandbox.Game.Entities.MyCubeGrid', name, '--all')
            self.assertEqual(code, 0, out)
            self.assertIn(f'{kind} Sandbox.Game.Entities.MyCubeGrid::{name}\n', out)
            for prefix in prefixes:
                self.assertNotIn(f'::{prefix}{name}\n', out)
        code, out = setk('search', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::GridSize', out)
        self.assertNotIn('::get_GridSize', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 2, out)
        self.assertNotIn('::get_GridSize', out.split('. Try ')[-1])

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


if __name__ == '__main__':
    unittest.main()
