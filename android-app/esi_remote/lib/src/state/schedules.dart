import 'dart:async';

import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../net/esi_api.dart';
import '../protocol/models.dart';
import 'connection.dart';

/// Scheduled shutdown / restart (fork addition: 定时关机 / 定时重启).
///
/// The PC agent owns the schedules and the clock; the phone only creates, lists and cancels
/// them. Kept beside the power provider so the Power screen reads like one feature.
class PowerSchedulesNotifier extends Notifier<AsyncSlice<PowerScheduleList>> {
  @override
  AsyncSlice<PowerScheduleList> build() {
    // Deferred for the same reason as the other providers: refresh() assigns to `state`, and
    // build() has to return before there is a state to assign to.
    scheduleMicrotask(() => unawaited(refresh()));
    return const AsyncSlice<PowerScheduleList>.busy();
  }

  Future<void> refresh() async {
    final api = ref.read(apiProvider);
    if (api == null) return;
    state = await runSlice(() async {
      final json = await api.getJson('/power/schedules');
      return PowerScheduleList.fromJson(json);
    });
  }

  Future<({bool ok, String message})> create({
    required String kind,
    required String repeat,
    int? at,
    int? hour,
    int? minute,
    int graceSeconds = 60,
    bool force = false,
    String? message,
  }) async {
    final api = ref.read(apiProvider);
    if (api == null) {
      return (ok: false, message: 'No PC is selected.');
    }
    try {
      await api.postJson('/power/schedules', body: <String, dynamic>{
        'kind': kind,
        'repeat': repeat,
        'graceSeconds': graceSeconds,
        'force': force,
        if (at != null) 'at': at,
        if (hour != null) 'hour': hour,
        if (minute != null) 'minute': minute,
        if (message != null && message.isNotEmpty) 'message': message,
      });
      await refresh();
      return (ok: true, message: 'Schedule saved on the PC.');
    } on EsiApiException catch (e) {
      return (ok: false, message: e.displayMessage);
    } on EsiNetworkException catch (e) {
      return (ok: false, message: e.message);
    }
  }

  Future<({bool ok, String message})> cancel(String id) async {
    final api = ref.read(apiProvider);
    if (api == null) {
      return (ok: false, message: 'No PC is selected.');
    }
    try {
      await api.deleteJson('/power/schedules/$id');
      await refresh();
      return (ok: true, message: 'Schedule cancelled.');
    } on EsiApiException catch (e) {
      return (ok: false, message: e.displayMessage);
    } on EsiNetworkException catch (e) {
      return (ok: false, message: e.message);
    }
  }
}

final powerSchedulesProvider =
    NotifierProvider<PowerSchedulesNotifier, AsyncSlice<PowerScheduleList>>(
        PowerSchedulesNotifier.new);
