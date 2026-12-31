import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import 'src/state/connection.dart';
import 'src/ui/router.dart';

/// Entry point.
///
/// The only thing done before the first frame is reading which PC was last selected,
/// because the whole app's chrome depends on it. Everything else loads lazily through
/// Riverpod, so a slow or absent PC never delays the shell appearing.
void main() {
  WidgetsFlutterBinding.ensureInitialized();
  configureSystemChrome();
  runApp(const ProviderScope(child: EsiBootstrap()));
}

/// Restores the last-selected machine, then hands over to the router.
class EsiBootstrap extends ConsumerStatefulWidget {
  const EsiBootstrap({super.key});

  @override
  ConsumerState<EsiBootstrap> createState() => _EsiBootstrapState();
}

class _EsiBootstrapState extends ConsumerState<EsiBootstrap> with WidgetsBindingObserver {
  late final Future<void> _ready = _bootstrap();

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    // Phones move between Wi-Fi and mobile data while the app sits in the background. The
    // handshake that says what the PC can do is fetched once per connection; re-reading it on
    // resume keeps the feature gates (Screen control, media, apps...) honest instead of stuck
    // on whatever was true when the app was last in front.
    if (state == AppLifecycleState.resumed && ref.read(activeMachineProvider)?.isPaired == true) {
      ref.read(connectionProvider.notifier).refresh();
    }
  }

  Future<void> _bootstrap() async {
    await ref.read(activeDeviceIdProvider.notifier).initialise();
    // Load the stored machines before deciding where to land, so a paired phone opens on the
    // dashboard rather than the "find a PC" page it only ever needs once.
    await ref.read(machineListProvider.notifier).reload();
    final machines = ref.read(machineListProvider);
    final paired = machines.any((m) => m.isPaired);
    if (paired) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        final path = appRouter.routerDelegate.currentConfiguration.uri.path;
        if (path == '/onboarding' || path.isEmpty) {
          appRouter.go('/dashboard');
        }
      });
    }
  }

  @override
  Widget build(BuildContext context) => FutureBuilder<void>(
        future: _ready,
        builder: (context, snapshot) => EsiRemoteApp(),
      );
}
