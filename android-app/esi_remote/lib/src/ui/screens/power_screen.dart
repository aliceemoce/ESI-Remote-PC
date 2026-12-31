import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../data/machine_store.dart';
import '../../net/wol.dart';
import '../../protocol/protocol_constants.dart';
import '../../protocol/models.dart';
import '../../state/connection.dart';
import '../../state/discovery.dart';
import '../../state/metrics.dart';
import '../../state/schedules.dart';
import '../format.dart';
import '../shell.dart';
import '../theme.dart';
import '../widgets/panel.dart';
import '../widgets/states.dart';

/// Power, and Wake-on-LAN.
///
/// Every action is behind a confirmation that says what will happen *on the PC*, in the
/// words the person at that keyboard would use. A dialog that says "Are you sure?" tells
/// the user nothing they did not already suspect; one that says "Windows will ask open
/// applications to close, and any that block will keep the machine alive" is worth
/// reading.
class PowerScreen extends ConsumerWidget {
  const PowerScreen({super.key});

  @override
  Widget build(BuildContext context, WidgetRef ref) => RequiresPairing(
        builder: (context, ref, connection) {
          final status = ref.watch(powerProvider);
          final machine = ref.watch(activeMachineProvider)!;
          if (!connection.supports(EsiFeature.power)) {
            return const FeatureUnavailable(feature: 'power', label: 'Power control');
          }

          return OfflineGuard(
            connection: connection,
            child: EsiPage(
              title: 'Power',
              subtitle: _subtitle(status.value),
              onRefresh: () => ref.read(powerProvider.notifier).refresh(),
              children: <Widget>[
                const Padding(
                  padding: EdgeInsets.symmetric(horizontal: EsiSpace.lg),
                  child: _PowerStatusPanel(),
                ),
                const SizedBox(height: EsiSpace.md),
                const Padding(
                  padding: EdgeInsets.symmetric(horizontal: EsiSpace.lg),
                  child: _SchedulePanel(),
                ),
                const SizedBox(height: EsiSpace.md),
                Padding(
                  padding: const EdgeInsets.symmetric(horizontal: EsiSpace.lg),
                  child: _WakePanel(machine: machine),
                ),
                const SizedBox(height: EsiSpace.md),
                for (final group in _actionGroups)
                  Padding(
                    padding: const EdgeInsets.fromLTRB(
                      EsiSpace.lg,
                      EsiSpace.md,
                      EsiSpace.lg,
                      0,
                    ),
                    child: _ActionGroup(
                      title: group.title,
                      actions: group.actions,
                    ),
                  ),
              ],
            ),
          );
        },
      );

  static String _subtitle(PowerStatus? status) {
    if (status == null) return 'Reading the machine state';
    final bits = <String>[status.state];
    if (status.isLocked) bits.add('locked');
    if (status.loggedIn && status.activeUser != null) bits.add(status.activeUser!);
    if (status.pendingPowerAction != null) bits.add('${status.pendingPowerAction} pending');
    return bits.join(' · ');
  }
}

class _PowerStatusPanel extends ConsumerWidget {
  const _PowerStatusPanel();

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final slice = ref.watch(powerProvider);
    final status = slice.value;
    return EsiPanel(
      title: 'Machine state',
      severity: status == null
          ? Severity.unknown
          : status.state == 'online'
              ? Severity.nominal
              : Severity.elevated,
      child: slice.loading && status == null
          ? const EsiLoading(height: 120)
          : EsiReadoutList(
              children: <Widget>[
                EsiReadout(
                  label: 'State',
                  value: status?.state,
                  severity: status?.state == 'online' ? Severity.nominal : Severity.elevated,
                ),
                EsiReadout(
                  label: 'Signed in',
                  value: status == null ? null : (status.loggedIn ? 'yes' : 'no'),
                  severity: status?.loggedIn ?? false ? Severity.nominal : Severity.elevated,
                ),
                EsiReadout(label: 'User', value: status?.activeUser),
                EsiReadout(
                  label: 'Locked',
                  value: status == null ? null : (status.isLocked ? 'yes' : 'no'),
                ),
                EsiReadout(
                  label: 'Last boot',
                  value: formatRelative(status?.lastBoot),
                ),
                EsiReadout(
                  label: 'Supports sleep',
                  value: status == null ? null : (status.supportsSleep ? 'yes' : 'no'),
                ),
                EsiReadout(
                  label: 'Supports hibernate',
                  value: status == null ? null : (status.supportsHibernate ? 'yes' : 'no'),
                ),
                EsiReadout(
                  label: 'Pending action',
                  value: status?.pendingPowerAction,
                  severity: status?.pendingPowerAction == null ? Severity.nominal : Severity.elevated,
                ),
              ],
            ),
    );
  }
}

class _WakePanel extends ConsumerStatefulWidget {
  const _WakePanel({required this.machine});

  final PairedMachine machine;

  @override
  ConsumerState<_WakePanel> createState() => _WakePanelState();
}

class _WakePanelState extends ConsumerState<_WakePanel> {
  final TextEditingController _mac = TextEditingController();
  bool _busy = false;

  @override
  void initState() {
    super.initState();
    _mac.text = widget.machine.macAddress ?? '';
  }

  @override
  void dispose() {
    _mac.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final slice = ref.watch(wakeProvider);
    final normalised = WakeOnLan.normaliseMac(_mac.text);
    final valid = normalised != null;

    return EsiPanel(
      title: 'Wake on LAN',
      severity: valid ? Severity.nominal : Severity.unknown,
      footnote: slice.value == null
          ? 'The phone sends the magic packet directly, which only works while the PC is '
              'asleep but not powered off.'
          : null,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        mainAxisSize: MainAxisSize.min,
        children: <Widget>[
          Text(
            'The phone sends the magic packet itself, so this works even though nothing on '
            'the PC is running to answer a request. The PC has to be armed for it in the '
            'BIOS and in its network adapter.',
            style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 12.5),
          ),
          const SizedBox(height: EsiSpace.md),
          TextField(
            controller: _mac,
            autocorrect: false,
            onChanged: (_) => setState(() {}),
            style: EsiType.mono.copyWith(color: EsiPalette.ink, fontSize: 13),
            decoration: InputDecoration(
              labelText: 'MAC address',
              hintText: 'AA:BB:CC:DD:EE:FF',
              errorText: _mac.text.trim().isNotEmpty && !valid
                  ? 'That is not a MAC address'
                  : null,
            ),
          ),
          const SizedBox(height: EsiSpace.md),
          Row(
            children: <Widget>[
              Expanded(
                child: FilledButton.icon(
                  onPressed: valid && !_busy ? _wake : null,
                  icon: const Icon(Icons.bolt, size: 17),
                  label: const Text('Send magic packet'),
                ),
              ),
              const SizedBox(width: EsiSpace.sm),
              EsiIconAction(
                icon: Icons.arrow_forward,
                tooltip: 'Ask the agent to send it instead',
                onPressed: valid && !_busy ? _relay : null,
              ),
            ],
          ),
          if (slice.error != null) ...<Widget>[
            const SizedBox(height: EsiSpace.md),
            Text(
              slice.error!,
              style: EsiType.body.copyWith(color: EsiPalette.alarm, fontSize: 12.5),
            ),
          ],
          if (slice.value != null) ...<Widget>[
            const SizedBox(height: EsiSpace.md),
            Text(
              'Sent ${slice.value!.sent} datagrams. Sending is not the same as waking: if '
              'the machine does not come up, Wake-on-LAN is probably not armed on it.',
              style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 12),
            ),
            if (slice.value!.readiness != null) ...<Widget>[
              const SizedBox(height: EsiSpace.sm),
              const _WolReadinessNote(),
            ],
          ],
        ],
      ),
    );
  }

  Future<void> _wake() async {
    final normalised = WakeOnLan.normaliseMac(_mac.text);
    if (normalised == null) return;
    setState(() => _busy = true);
    await ref.read(wakeProvider.notifier).wake(normalised);
    if (mounted) setState(() => _busy = false);
  }

  Future<void> _relay() async {
    final normalised = WakeOnLan.normaliseMac(_mac.text);
    if (normalised == null) return;
    final outcome = await ref.read(wakeProvider.notifier).relay(normalised);
    if (!mounted) return;
    showOutcome(context, outcome);
  }
}

class _WolReadinessNote extends ConsumerWidget {
  const _WolReadinessNote();

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final readiness = ref.watch(wakeProvider).value?.readiness;
    if (readiness == null) return const SizedBox.shrink();
    if (readiness.ready && readiness.issues.isEmpty) {
      return Row(
        children: <Widget>[
          const Icon(Icons.check_circle_outline, size: 14, color: EsiPalette.signal),
          const SizedBox(width: EsiSpace.sm),
          Expanded(
            child: Text(
              'The PC reports that Wake-on-LAN is armed on '
              '${readiness.armedDevices.length} adapter'
              '${readiness.armedDevices.length == 1 ? '' : 's'}.',
              style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 12),
            ),
          ),
        ],
      );
    }
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: <Widget>[
        Row(
          children: <Widget>[
            const Icon(Icons.warning_amber_rounded, size: 14, color: EsiPalette.flare),
            const SizedBox(width: EsiSpace.sm),
            Expanded(
              child: Text(
                'The PC reports problems with Wake-on-LAN:',
                style: EsiType.body.copyWith(color: EsiPalette.flare, fontSize: 12),
              ),
            ),
          ],
        ),
        for (final issue in readiness.issues)
          Padding(
            padding: const EdgeInsets.only(left: EsiSpace.xl, top: EsiSpace.xs),
            child: Text('· $issue', style: EsiType.mono.copyWith(fontSize: 11)),
          ),
        if (readiness.hiberbootEnabled)
          Padding(
            padding: const EdgeInsets.only(left: EsiSpace.xl, top: EsiSpace.xs),
            child: Text(
              '· Fast startup is on, which turns a restart into a hibernation and breaks '
              'Wake-on-LAN after a restart.',
              style: EsiType.mono.copyWith(fontSize: 11, color: EsiPalette.flare),
            ),
          ),
      ],
    );
  }
}

class _ActionGroup extends StatelessWidget {
  const _ActionGroup({required this.title, required this.actions});

  final String title;
  final List<PowerActionRequest> actions;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: <Widget>[
          Text(title, style: EsiType.label),
          const SizedBox(height: EsiSpace.sm),
          EsiGrid(
            children: <Widget>[
              for (final action in actions) _ActionTile(action: action),
            ],
          ),
        ],
      );
}

class _ActionTile extends ConsumerWidget {
  const _ActionTile({required this.action});

  final PowerActionRequest action;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final accent = action.destructive ? EsiPalette.alarm : EsiPalette.signal;
    return Material(
      color: Colors.transparent,
      child: InkWell(
        onTap: () => _run(context, ref),
        borderRadius: EsiRadius.panel,
        child: EsiSurface(
          padding: const EdgeInsets.all(EsiSpace.lg),
          border: EsiPalette.edge,
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: <Widget>[
              Row(
                children: <Widget>[
                  Container(
                    width: 26,
                    height: 26,
                    decoration: BoxDecoration(
                      color: accent.withValues(alpha: 0.12),
                      borderRadius: EsiRadius.chip,
                    ),
                    child: Icon(_iconFor(action.action), size: 15, color: accent),
                  ),
                  const Spacer(),
                  Icon(Icons.chevron_right, size: 16, color: EsiPalette.faint),
                ],
              ),
              const SizedBox(height: EsiSpace.md),
              Text(action.title, style: EsiType.subtitle.copyWith(fontSize: 14)),
              const SizedBox(height: EsiSpace.xs),
              Text(
                action.consequence,
                style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 11.5),
                maxLines: 3,
                overflow: TextOverflow.ellipsis,
              ),
            ],
          ),
        ),
      ),
    );
  }

  static IconData _iconFor(EsiPowerAction action) => switch (action) {
        EsiPowerAction.shutdown => Icons.power_settings_new,
        EsiPowerAction.restart => Icons.restart_alt,
        EsiPowerAction.sleep => Icons.bedtime_outlined,
        EsiPowerAction.hibernate => Icons.ac_unit,
        EsiPowerAction.lock => Icons.lock_outline,
        EsiPowerAction.signout => Icons.logout,
        EsiPowerAction.forceRestart => Icons.dangerous_outlined,
        EsiPowerAction.wake => Icons.bolt,
      };

  Future<void> _run(BuildContext context, WidgetRef ref) async {
    final ok = await EsiConfirmDialog.show(
      context,
      title: action.title,
      body: '${action.question}\n\n${action.consequence}',
      confirmLabel: action.title,
      destructive: action.destructive,
      requiresTyping: action.requiresTyping,
      details: <Widget>[
        EsiDetailRow(
          label: 'Countdown',
          value: action.delaySeconds == 0
              ? 'immediate'
              : '${action.delaySeconds} seconds on the PC',
        ),
        if (action.force)
          const EsiDetailRow(
            label: 'Forced',
            value: 'applications are not asked',
            valueColour: EsiPalette.alarm,
          ),
      ],
    );
    if (!ok || !context.mounted) return;

    final outcome = await ref
        .read(powerProvider.notifier)
        .act(PowerActionRequest(
          action: action.action,
          title: action.title,
          question: action.question,
          consequence: action.consequence,
          destructive: action.destructive,
          requiresTyping: action.requiresTyping,
          force: action.force,
          delaySeconds: action.delaySeconds,
        ));
    if (!context.mounted) return;
    showOutcome(context, outcome);
  }
}

class _ActionGroupSpec {
  const _ActionGroupSpec(this.title, this.actions);
  final String title;
  final List<PowerActionRequest> actions;
}

final List<_ActionGroupSpec> _actionGroups = <_ActionGroupSpec>[
  _ActionGroupSpec('The user is still there', <PowerActionRequest>[
    powerActionCatalogue[0],
    powerActionCatalogue[1],
  ]),
  _ActionGroupSpec('Suspend without losing work', <PowerActionRequest>[
    powerActionCatalogue[2],
    powerActionCatalogue[3],
  ]),
  _ActionGroupSpec('Take the machine down', <PowerActionRequest>[
    powerActionCatalogue[4],
    powerActionCatalogue[5],
    powerActionCatalogue[6],
  ]),
];

String _pad2(int value) => value.toString().padLeft(2, '0');

String _describeSchedule(PowerSchedule s) {
  final what = s.isRestart ? 'Restart' : 'Shutdown';
  if (s.isDaily) {
    return '$what every day at ${_pad2(s.hour ?? 0)}:${_pad2(s.minute ?? 0)}';
  }
  final at = s.at;
  if (at == null) return '$what once';
  final t = DateTime.fromMillisecondsSinceEpoch(at * 1000);
  return '$what once at ${t.year}-${_pad2(t.month)}-${_pad2(t.day)} '
      '${_pad2(t.hour)}:${_pad2(t.minute)}';
}

/// Scheduled shutdown / restart (fork addition: 定时关机 / 定时重启).
///
/// The schedules are stored and timed by the PC agent, not the phone: a timer that lived on
/// the phone would stop the moment the app was swiped away.
class _SchedulePanel extends ConsumerStatefulWidget {
  const _SchedulePanel();

  @override
  ConsumerState<_SchedulePanel> createState() => _SchedulePanelState();
}

class _SchedulePanelState extends ConsumerState<_SchedulePanel> {
  bool _busy = false;

  @override
  Widget build(BuildContext context) {
    final slice = ref.watch(powerSchedulesProvider);
    final schedules = slice.value?.schedules ?? const <PowerSchedule>[];

    return EsiPanel(
      title: 'Scheduled power',
      subtitle: 'Timed shutdown or restart, run by the PC agent itself.',
      severity: schedules.isEmpty ? Severity.unknown : Severity.elevated,
      trailing: EsiIconAction(
        icon: Icons.refresh,
        tooltip: 'Reload schedules',
        onPressed: _busy ? null : () => ref.read(powerSchedulesProvider.notifier).refresh(),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        mainAxisSize: MainAxisSize.min,
        children: <Widget>[
          Text(
            'Schedules live on the PC, so they fire even when the phone is off or on another '
            'network. A one-off schedule is removed after it runs; a daily schedule repeats '
            'at the same PC-local time every day.',
            style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 12.5),
          ),
          const SizedBox(height: EsiSpace.md),
          if (slice.error != null)
            Padding(
              padding: const EdgeInsets.only(bottom: EsiSpace.sm),
              child: Text(
                slice.error!,
                style: EsiType.body.copyWith(color: EsiPalette.alarm, fontSize: 12.5),
              ),
            ),
          if (slice.loading && slice.value == null)
            const EsiLoading(height: 72)
          else if (schedules.isEmpty)
            Text(
              'Nothing scheduled.',
              style: EsiType.body.copyWith(color: EsiPalette.faint, fontSize: 12.5),
            )
          else
            for (final schedule in schedules)
              _ScheduleRow(
                schedule: schedule,
                onCancel: _busy ? null : () => _cancel(schedule),
              ),
          const SizedBox(height: EsiSpace.md),
          Row(
            children: <Widget>[
              Expanded(
                child: FilledButton.icon(
                  onPressed: _busy ? null : () => _add('shutdown'),
                  icon: const Icon(Icons.power_settings_new, size: 17),
                  label: const Text('Schedule shutdown'),
                ),
              ),
              const SizedBox(width: EsiSpace.sm),
              EsiIconAction(
                icon: Icons.restart_alt,
                tooltip: 'Schedule restart',
                onPressed: _busy ? null : () => _add('restart'),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Future<void> _add(String kind) async {
    final draft = await showDialog<_ScheduleDraft>(
      context: context,
      builder: (context) => _ScheduleDialog(kind: kind),
    );
    if (draft == null || !mounted) return;
    setState(() => _busy = true);
    final outcome = await ref.read(powerSchedulesProvider.notifier).create(
          kind: kind,
          repeat: draft.repeat,
          at: draft.at,
          hour: draft.hour,
          minute: draft.minute,
          graceSeconds: 60,
          force: draft.force,
        );
    if (!mounted) return;
    setState(() => _busy = false);
    showOutcome(context, outcome);
  }

  Future<void> _cancel(PowerSchedule schedule) async {
    final ok = await EsiConfirmDialog.show(
      context,
      title: 'Cancel schedule',
      body: '${_describeSchedule(schedule)} will no longer run on the PC. '
          'Nothing is shut down now.',
      confirmLabel: 'Cancel schedule',
      destructive: true,
    );
    if (!ok || !mounted) return;
    setState(() => _busy = true);
    final outcome = await ref.read(powerSchedulesProvider.notifier).cancel(schedule.id);
    if (!mounted) return;
    setState(() => _busy = false);
    showOutcome(context, outcome);
  }
}

class _ScheduleRow extends StatelessWidget {
  const _ScheduleRow({required this.schedule, required this.onCancel});

  final PowerSchedule schedule;
  final VoidCallback? onCancel;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(bottom: EsiSpace.sm),
        child: EsiSurface(
          padding: const EdgeInsets.fromLTRB(
            EsiSpace.md,
            EsiSpace.sm,
            EsiSpace.xs,
            EsiSpace.sm,
          ),
          border: EsiPalette.edge,
          child: Row(
            children: <Widget>[
              Icon(
                schedule.isRestart ? Icons.restart_alt : Icons.power_settings_new,
                size: 16,
                color: EsiPalette.flare,
              ),
              const SizedBox(width: EsiSpace.sm),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  mainAxisSize: MainAxisSize.min,
                  children: <Widget>[
                    Text(
                      _describeSchedule(schedule),
                      style: EsiType.body.copyWith(fontSize: 12.5),
                    ),
                    Text(
                      'next ${formatRelative(schedule.nextRunAt)}'
                      '${schedule.force ? ' · force close apps' : ''}',
                      style: EsiType.mono.copyWith(color: EsiPalette.dim, fontSize: 11),
                    ),
                  ],
                ),
              ),
              EsiIconAction(
                icon: Icons.close,
                tooltip: 'Cancel this schedule',
                onPressed: onCancel,
                size: 32,
              ),
            ],
          ),
        ),
      );
}

class _ScheduleDraft {
  const _ScheduleDraft({
    required this.repeat,
    this.at,
    this.hour,
    this.minute,
    this.force = false,
  });

  final String repeat;
  final int? at;
  final int? hour;
  final int? minute;
  final bool force;
}

class _ScheduleDialog extends StatefulWidget {
  const _ScheduleDialog({required this.kind});

  final String kind;

  @override
  State<_ScheduleDialog> createState() => _ScheduleDialogState();
}

class _ScheduleDialogState extends State<_ScheduleDialog> {
  bool _daily = false;
  late DateTime _date;
  late TimeOfDay _time;
  bool _force = false;
  String? _error;

  @override
  void initState() {
    super.initState();
    final now = DateTime.now();
    _date = DateTime(now.year, now.month, now.day);
    _time = TimeOfDay(hour: (now.hour + 1) % 24, minute: now.minute);
  }

  @override
  Widget build(BuildContext context) {
    final isRestart = widget.kind == 'restart';
    final what = isRestart ? 'restart' : 'shut down';
    return AlertDialog(
      title: Text(isRestart ? 'Schedule restart' : 'Schedule shutdown'),
      content: SingleChildScrollView(
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: <Widget>[
            Wrap(
              spacing: EsiSpace.sm,
              children: <Widget>[
                ChoiceChip(
                  label: const Text('Once'),
                  selected: !_daily,
                  onSelected: (_) => setState(() {
                    _daily = false;
                    _error = null;
                  }),
                ),
                ChoiceChip(
                  label: const Text('Every day'),
                  selected: _daily,
                  onSelected: (_) => setState(() {
                    _daily = true;
                    _error = null;
                  }),
                ),
              ],
            ),
            const SizedBox(height: EsiSpace.md),
            Wrap(
              spacing: EsiSpace.sm,
              runSpacing: EsiSpace.sm,
              children: <Widget>[
                if (!_daily)
                  OutlinedButton.icon(
                    onPressed: _pickDate,
                    icon: const Icon(Icons.event, size: 16),
                    label: Text(
                      '${_date.year}-${_pad2(_date.month)}-${_pad2(_date.day)}',
                    ),
                  ),
                OutlinedButton.icon(
                  onPressed: _pickTime,
                  icon: const Icon(Icons.schedule, size: 16),
                  label: Text('${_pad2(_time.hour)}:${_pad2(_time.minute)}'),
                ),
              ],
            ),
            const SizedBox(height: EsiSpace.sm),
            Text(
              _daily
                  ? 'The PC will $what at this time every day, in the PC\'s own local time.'
                  : 'The PC will $what once at this moment, in the PC\'s own local time. '
                      'Pick a time in the future.',
              style: EsiType.body.copyWith(color: EsiPalette.dim, fontSize: 12),
            ),
            const SizedBox(height: EsiSpace.sm),
            SwitchListTile(
              contentPadding: EdgeInsets.zero,
              title: const Text('Force close apps'),
              subtitle: const Text('Do not let open apps block the shutdown'),
              value: _force,
              onChanged: (value) => setState(() => _force = value),
            ),
            if (_error != null) ...<Widget>[
              const SizedBox(height: EsiSpace.sm),
              Text(
                _error!,
                style: EsiType.body.copyWith(color: EsiPalette.alarm, fontSize: 12),
              ),
            ],
          ],
        ),
      ),
      actions: <Widget>[
        TextButton(
          onPressed: () => Navigator.of(context).pop(),
          child: const Text('Cancel'),
        ),
        FilledButton(onPressed: _submit, child: const Text('Schedule')),
      ],
    );
  }

  Future<void> _pickDate() async {
    final now = DateTime.now();
    final today = DateTime(now.year, now.month, now.day);
    final picked = await showDatePicker(
      context: context,
      initialDate: _date.isBefore(today) ? today : _date,
      firstDate: today,
      lastDate: today.add(const Duration(days: 366)),
    );
    if (picked != null && mounted) {
      setState(() {
        _date = picked;
        _error = null;
      });
    }
  }

  Future<void> _pickTime() async {
    final picked = await showTimePicker(context: context, initialTime: _time);
    if (picked != null && mounted) {
      setState(() {
        _time = picked;
        _error = null;
      });
    }
  }

  void _submit() {
    if (_daily) {
      Navigator.of(context).pop(_ScheduleDraft(
        repeat: 'daily',
        hour: _time.hour,
        minute: _time.minute,
        force: _force,
      ));
      return;
    }
    final when = DateTime(
      _date.year,
      _date.month,
      _date.day,
      _time.hour,
      _time.minute,
    );
    if (!when.isAfter(DateTime.now())) {
      setState(() => _error = 'Pick a time in the future.');
      return;
    }
    Navigator.of(context).pop(_ScheduleDraft(
      repeat: 'once',
      at: when.millisecondsSinceEpoch ~/ 1000,
      force: _force,
    ));
  }
}
