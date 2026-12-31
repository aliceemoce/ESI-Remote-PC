import 'package:esi_remote/src/protocol/models.dart';
import 'package:flutter_test/flutter_test.dart';

/// Fork addition: scheduled shutdown / restart (定时关机 / 定时重启).
void main() {
  group('PowerSchedule', () {
    test('parses a one-off shutdown', () {
      final s = PowerSchedule.fromJson(<String, dynamic>{
        'id': 'abc',
        'kind': 'shutdown',
        'repeat': 'once',
        'at': 1768481400,
        'hour': null,
        'minute': null,
        'graceSeconds': 60,
        'force': true,
        'message': '晚安',
        'createdAt': 1768481000,
        'createdBy': '20S',
        'nextRunAt': 1768481400,
        'lastRunAt': null,
      });

      expect(s.id, 'abc');
      expect(s.kind, 'shutdown');
      expect(s.isDaily, isFalse);
      expect(s.isRestart, isFalse);
      expect(s.at, 1768481400);
      expect(s.hour, isNull);
      expect(s.graceSeconds, 60);
      expect(s.force, isTrue);
      expect(s.message, '晚安');
      expect(s.createdBy, '20S');
      expect(s.nextRunAt, 1768481400);
      expect(s.lastRunAt, isNull);
    });

    test('parses a daily restart inside the list envelope', () {
      final list = PowerScheduleList.fromJson(<String, dynamic>{
        'serverTime': 1768481000,
        'schedules': <dynamic>[
          <String, dynamic>{
            'id': 'x',
            'kind': 'restart',
            'repeat': 'daily',
            'hour': 23,
            'minute': 30,
            'graceSeconds': 60,
            'force': false,
            'createdAt': 1768481000,
            'createdBy': null,
            'nextRunAt': 1768529400,
            'lastRunAt': null,
          },
        ],
      });

      expect(list.serverTime, 1768481000);
      final s = list.schedules.single;
      expect(s.isDaily, isTrue);
      expect(s.isRestart, isTrue);
      expect(s.hour, 23);
      expect(s.minute, 30);
      expect(s.at, isNull);
      expect(s.message, isNull);
      expect(s.lastRunAt, isNull);
    });

    test('an empty list parses without inventing entries', () {
      final list = PowerScheduleList.fromJson(<String, dynamic>{
        'serverTime': 1,
        'schedules': <dynamic>[],
      });

      expect(list.schedules, isEmpty);
    });
  });
}
