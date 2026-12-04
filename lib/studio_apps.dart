part of 'studio.dart';

class _ApplicationPicker extends StatefulWidget {
  const _ApplicationPicker({this.read});
  final Future<List<Json>> Function()? read;

  @override
  State<_ApplicationPicker> createState() => _ApplicationPickerState();
}

class _ApplicationPickerState extends State<_ApplicationPicker> {
  late final Future<List<Json>>? applications = widget.read?.call();
  String query = '';

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('选择应用'),
    content: SizedBox(
      width: 440,
      child: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          const Text('选择正在运行的应用；未打开的应用可从 exe 文件选择。'),
          const SizedBox(height: 12),
          TextField(
            decoration: const InputDecoration(
              labelText: '搜索应用或进程名',
              prefixIcon: Icon(Icons.search_rounded),
            ),
            onChanged: (value) => setState(() => query = value.toLowerCase()),
          ),
          const SizedBox(height: 8),
          SizedBox(
            height: math.min(290, MediaQuery.sizeOf(context).height * .38),
            child: FutureBuilder<List<Json>>(
              future: applications,
              builder: (context, snapshot) {
                if (snapshot.connectionState == ConnectionState.waiting) {
                  return const Center(child: CircularProgressIndicator());
                }
                if (applications == null || snapshot.hasError) {
                  return const Center(child: Text('应用列表暂不可用，请选择 exe 文件。'));
                }
                final visible = snapshot.requireData
                    .where(
                      (application) =>
                          '${application['name']} ${application['process']}'
                              .toLowerCase()
                              .contains(query),
                    )
                    .toList();
                if (visible.isEmpty) {
                  return const Center(child: Text('没有找到应用，可从 exe 文件选择。'));
                }
                return ListView.builder(
                  itemCount: visible.length,
                  itemBuilder: (context, index) {
                    final application = visible[index];
                    return ListTile(
                      leading: const Icon(Icons.apps_rounded),
                      title: Text(application['name'] as String),
                      subtitle: Text(application['process'] as String),
                      onTap: () => Navigator.pop(
                        context,
                        application['process'] as String,
                      ),
                    );
                  },
                );
              },
            ),
          ),
        ],
      ),
    ),
    actions: [
      TextButton(
        onPressed: () => Navigator.pop(context),
        child: const Text('取消'),
      ),
      OutlinedButton.icon(
        icon: const Icon(Icons.folder_open_rounded),
        label: const Text('选择 exe 文件'),
        onPressed: () async {
          final file = await FileSelectorWindows().openFile(
            acceptedTypeGroups: [
              const XTypeGroup(label: 'Windows 应用', extensions: ['exe']),
            ],
          );
          if (context.mounted && file != null) {
            Navigator.pop(context, file.name);
          }
        },
      ),
    ],
  );
}
