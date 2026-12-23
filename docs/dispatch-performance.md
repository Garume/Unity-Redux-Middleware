# Dispatch の処理時間とメモリ確保

Unity 6000.6.5f1 の Windows x64 プレイヤーで、変更前（`da96801`）と変更後を同じ実行ファイルに組み込んで比較しました。
CPU は AMD Ryzen AI 9 HX 370 です。
どちらも IL2CPP、App UI 1.0.6 の Redux、UniTask 2.5.4、R3 1.1.11 を使いました。

## 1 回あたりの測定結果

処理時間の単位はナノ秒です。
倍率は変更前の時間を変更後の時間で割った値です。
右端は Unity Profiler が記録したマネージドメモリの確保回数で、単位はバイトではありません。

| 操作 | 変更前 (ns) | 変更後 (ns) | 倍率 | GC.Alloc 回数（前 → 後） |
| --- | ---: | ---: | ---: | ---: |
| 0 段の Dispatch | 131.4 | 15.0 | 8.8 倍 | 1 → 0 |
| 4 段の Dispatch | 1,662.4 | 52.1 | 31.9 倍 | 17 → 0 |
| 4 段の DispatchAsync | 2,257.8 | 42.1 | 53.7 倍 | 21 → 0 |
| 8 段の Dispatch | 3,275.6 | 106.2 | 30.9 倍 | 33 → 0 |
| 2 種類の文字列を交互に送信 | 241.5 | 33.0 | 7.3 倍 | 3 → 0 |
| ExceptionMiddleware | 610.1 | 36.3 | 16.8 倍 | 5 → 0 |
| CreateSlice で更新 | 616.2 | 463.7 | 1.3 倍 | 4 → 3 |
| CreateSlice で `Action<int>` を再利用 | 3,018.8 | 2,923.8 | 1.0 倍 | 14 → 13 |
| CreateFastSlice で更新 | 616.2 | 109.2 | 5.6 倍 | 4 → 0 |
| CreateFastSlice で `Action<int>` を再利用 | 3,018.8 | 109.5 | 27.6 倍 | 14 → 0 |
| CreateFastSlice にアクション名と int を指定 | 3,213.2 | 165.9 | 19.4 倍 | 16 → 1 |
| CreateFastSlice で Epic から再送 | 2,044.5 | 522.4 | 3.9 倍 | 11 → 0 |

## 数値の読み方

- 段数は、カウンターを増やして `next(action, token)` を返すミドルウェアの数です。
  この比較ではスライスを作らず、アクションを再利用しました。
- `DispatchAsync` は、ストアを作ったスレッドで全段が同期完了する場合を測りました。
  旧版の `Post` は計測用の `SynchronizationContext` で即座に実行し、フレーム待ちを除きました。
  ワーカースレッドとの往復や I/O の待ち時間は含みません。
- スライスの比較では、変更前はすべて `CreateSlice`、変更後は表に記載したメソッドを使いました。
  2 つの状態オブジェクトを交互に返し、購読者 1 件に通知しました。
  Epic は `app/request` を受けて `app/ping` を送り、2 つのアクションの処理をまとめて 1 回と数えました。
- `CreateSlice` では App UI がリデューサーを探すときにリストを作り、型付きペイロードの処理にリフレクションを使います。
  `CreateFastSlice` は登録済みのデリゲートを直接呼び出します。
  それでも `Dispatch("app/set", 1)` は `Action<int>` を毎回 1 個作るため、固定値の場合は作成済みのアクションを渡すとこの確保を省けます。

## 計測手順

[DispatchBenchmark.MeasureDispatch](../Assets/UnityReduxMiddleware/Tests/Runtime/DispatchBenchmark.cs) は Unity Test Runner の PlayMode から単独で実行できます。
エディターで実行した場合は、そのエディターの実行環境での値が Console に出ます。

表の計測では、このメソッドをプレイヤーの起動時に実行しました。
比較用に旧版の名前空間を変更し、旧版では `CreateFastSlice` を使う行と呼び出しだけを除きました。

1. 各操作を 1,500 回実行し、初期化とミドルウェアの初回構築を済ませます。
2. 処理時間は Development Build をオフにし、2 万回ずつ 9 セットの中央値を取ります。
   プレイヤーを 6 回起動して先に計測する版を毎回入れ替え、各起動で得た中央値の中央値を表に載せました。
3. 確保回数は Development Build をオンにし、現在のスレッドの `GC.Alloc` を `ProfilerRecorder` で 1,000 回分数えます。
   4 回の起動で各操作の確保回数が一致し、対照として `new object()` を実行すると毎回 1 件検出しました。

[DispatchAllocationTest](../Assets/UnityReduxMiddleware/Tests/Runtime/DispatchAllocationTest.cs) は、処理時間にしきい値を設けずにメモリ確保の再発を検査します。
アクションや状態の新規作成、ログ、アプリ独自のミドルウェアや購読者で発生する確保は、アプリ側でもプロファイラーで確認してください。
