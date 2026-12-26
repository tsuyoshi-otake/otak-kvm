# otak-kvm 検証トレーサビリティ

> 対象: ランタイム不具合修正（2026-10-07、未コミット作業ツリー、基点 `a162327`）
> 対応する設計: [DESIGN.md](DESIGN.md) / ログ: [LOGGING.md](LOGGING.md) / モデル: [specs/tla/](../specs/tla/)

各契約（Contract ID）について、要求 → 実装 → テスト → 検出証拠（fail-before / ミューテーション）→ モデルを一行で辿れるようにする。
「未実行」と書かれた項目は検証していない。GREEN として扱わないこと。

## 1. 観測された不具合と根本原因

| # | 症状（実機） | 根本原因 | 契約 |
|---|---|---|---|
| D1 | MWB 側の切断後、二度と再接続しない | `LegacyPeer.DisposeAsync` が RST 済みソケットで例外を投げ、`LegacyReconnector` のループが finally で死ぬ | C_REC_1, C_REC_2 |
| D2 | 切断したピアがルーターに残り続け、入力が死んだセッションへ送られる | `BridgeService` のポンプ終了がルーター登録を外さない | C_BR_1〜C_BR_5 |
| D3 | matrix.json に到達不能な「幽霊」スロットが溜まり、生きたピアの置き場が無くなる | MWB の相手の MachineId が接続ごとに変わるのに、配置が ID だけで判定していた（ID が変わったのは otak-kvm がハンドシェイクのランダムな Src を ID にしていたため。D10） | C_MAT_1〜C_MAT_5 |
| D4 | 相手から操作されても、このマシンで何も起きない | ルーターに自マシン宛イベントの配送先が無かった（注入経路が無い） | C_RT_1〜C_RT_3 |
| D5 | 相手側へ移った後、マウスで戻ってこられない | 相手画面上のポインタ位置を追跡しておらず、端への押し付けを検出できなかった | C_EDGE_1, C_OWN_3 |
| D6 | 死んだ ID へ切り替わると入力が吸い込まれ、持ち主が切断しても戻らない | 切替時の到達性確認が無く、切断時の所有権回収も無かった | C_OWN_1, C_OWN_2 |
| D7 | （実機では未観測。TLA+ が発見）① 再接続で置き換わった古いセッションの切断通知で、正常な相手から操作が戻る（F3/G2）② 切替と切断の競合で、ローカルに戻ってもカーソルが消えたまま（F6） | D6 修正後の切断ハンドラーが ID だけを見ており、確認と戻しが別ステップだった。カーソルの表示・非表示が遷移ごとの呼び出しで、所有権の書き込みと原子的でなかった | C_OWN_4, C_OWN_5 |
| D8 | （実機では未観測。監査 #12 で発見）① App の配置を保存すると、編集中に接続したピアの配置が消える ② matrix.json の書き込み途中で落ちると、次の起動で配置が空になり、壊れたファイルも上書きで失われる ③ 同じ ID を 2 マスに置けた | `saveMatrix` が App の配置を改訂番号なしでそのまま上書きしていた。ファイルを直接上書きし、読めないファイルを退避していなかった。`MachineMatrix` と `ReadMatrix` が重複を拒否していなかった | C_MAT_7〜C_MAT_11 |
| D9 | （監査 #11、実機の matrix.json とログで確認）① 16 マス中 13 マスが名前なしの幽霊で埋まり、新しい相手が NoRoom になる ② 幽霊の方向へ端を押すと NoLiveSession で 30 秒ごとに拒否が出るだけで、先の生きた相手へ進めない ③ 同名の PC が 2 台あると、生きている方のスロットを奪うことがある | MWB はハンドシェイクごとに MachineId を変える。幽霊は、名前を保存する前の版が新しい ID ごとに置いた古い ID（journal の 2026-10 の記録）。その後の配置は、名前なしの幽霊を新しい ID の置き場として 1 つずつ使い回すだけで、消す仕組みが無かった。名前のある相手は同名の規則で置かれて幽霊のマスを使わないので、幽霊は減らなかった。`GetNeighbour` は隣の 1 マスだけを見て生死を問わなかった。同名の規則は順序のない辞書を回し、接続中かを見ずに最初に見つけたスロットを奪っていた。生きたスロットを奪わないように直すと、古いセッションと重なる再接続は空きに置かれるので、「待ち」でそれを回収する | C_MAT_12〜C_MAT_14, C_EDGE_2 |
| D10 | （#46、実機）両方の PC で Connected と表示されるのに、マウスが MWB（PowerToys）の相手へ移らない | ① 相手の ID を Handshake のランダムな Src から取っていた。MWB は自分の ID を HandshakeAck の Src に入れ、こちらの Ack の Src（0 だった）を相手の ID として保存する。MWB はマウスとキーを `Des` が自分の ID か ALL のときだけ処理するので、こちらが知らない ID 宛てに送った入力は捨てられる ② 制御パケット（Hello、Heartbeat など）の Id が 0 で、MWB の `Receiver.PreProcess`（最近処理した 50 個の Id、初期値 0）に重複として捨てられ、名前が届かなかった。入力の Id はセッションごとに 1 から数え直し、再接続直後に重複になりえた ③ ID を正しく取ると、MWB の受信・送信 2 本の接続が同じ ID になり、2 本目がブリッジに拒否される（F4） | C_LEG_1, C_LEG_2, C_BR_3, C_BR_6, C_BR_7 |
| D11 | （#50、実機）MSI で 0.1.8 → 0.1.9 に更新しても、トレイの App が古い版のまま動き続け、手で起動し直すまで新しい画面が出ない（MSI の終了コードは 0、ディスクのファイルは新しい版） | 管理者の `msiexec /qb` では Restart Manager の操作役（conductor）がトレイの利用者ではなく、Restart Manager はトレイを起動し直せない（アプリケーション ログのイベント 10010 "Application SID does not match Conductor SID" と 10005）。トレイを閉じもしなかった。トレイの更新は Restart Manager の再起動登録（#39）だけに頼っていた | C_UPD_1〜C_UPD_4 |
| D12 | （#50、実機、この修正の最初の版）0.1.10 の版 A を入れてトレイを手で起動し直し、コミット違いの版 B を入れても、トレイが入れ替わらない（Service とエージェントは起動し直し、`Global\_MSIExecute` は無く、別プロセスからはディスクの dll が版 B と読めた） | 版の読み取りに使った `FileVersionInfo` は OS のローダーを通り、同じパスから読み込み済みのモジュールの値を返す。トレイには常に起動時の版が見え、「変わっていない」と判断し続けた。単体テストは読み込み済みのファイルを置き換えないので見えなかった | C_UPD_4 |

## 2. 契約一覧（Forward: 契約 → 実装 → テスト）

種別: S = Safety（悪いことが起きない）、L = Liveness（良いことがいずれ起きる）。

| Contract ID | 種別 | 契約 | 実装 | テスト |
|---|---|---|---|---|
| C_REC_1 | L | 確立済み Legacy セッションが RST/切断で落ちても、サーバーが再び到達可能なら再接続する。前提: サーバー再起動、公平なスケジューリング、キャンセルされていない | `LegacyReconnector` finally の dispose ガード | `LegacyConnectionResetTests.Reconnector_ReconnectsAfterConnectionReset`, `LegacyReconnectorTests.Reconnector_ReconnectsAfterServerDrop`, `Reconnector_AgainstDeadPort_BacksOffAndRetries` |
| C_REC_2 | S | `LegacyPeer.DisposeAsync` は冪等・有界（`PumpShutdownTimeout`=2s）で例外を投げない | `LegacyPeer.DisposeAsync`（`_disposeTask` CAS + BestEffort） | `LegacyConnectionResetTests.DisposeAsync_AfterConnectionReset_DoesNotThrow` |
| C_BR_1 | L | ピアの Incoming が完了したら、そのセッションはブリッジとルーターから外れ、`PeerDetached` が 1 回発火する | `BridgeService.OnPumpCompleted` → `FinishDetachAsync` | `PeerWhoseIncomingCompletes_IsAutoDetachedFromRouter`, `AfterAutoDetach_SameIdCanReattach`, `DetachedPeer_IsRemovedFromRouter` |
| C_BR_2 | S | 古いセッションの終了処理が、同じ ID の新しいセッションを消さない（インスタンス一致でのみ削除） | `PacketRouter.RemovePeer(IPeer)`, `TryRemove(KeyValuePair)` | `PacketRouterTests.RemovePeer_ByInstance_DoesNotEvictNewerPeerWithSameId` |
| C_BR_3 | S | 同じ ID の 2 つ目の生きたセッションは待機（standby、1008）になり、ルーターの登録は 1 つのまま。生きた primary と生きた待機がそろっていれば 3 つ目は拒否（1007）。Lost のセッションは新しいセッションに置き換わる（Lost の待機は 1003 StandbyReplaced） | `BridgeService.AttachPeer` | `AttachPeer_ReplacesStalePeerWithSameId`, `AttachingSamePeerTwice_Throws`, `AttachPeer_SecondLiveSessionWithSameId_BecomesTheStandby`, `AttachPeer_ThirdLiveSessionWithSameId_IsRefused`, `ANewSession_ReplacesALostStandby`, `BridgeDiagnosticsTests.SecondLiveSession_IsLoggedAsStandby_WithItsEndpointAndDirection`, `ALostStandbyReplaced_IsLoggedAsStandbyReplaced` |
| C_BR_4 | S | `disposeOnDetach: true`（受け入れ側）は外した後に dispose、再接続器所有は dispose しない | `FinishDetachAsync` | `OwnedPeer_IsDisposedOnAutoDetach`, `UnownedPeer_IsNotDisposedOnAutoDetach` |
| C_BR_5 | S | ルーターからの削除は `PeerDetached` 発火より先に起きる（happens-before） | `_membershipGate` 内で削除 → 発火 | （直接のテスト無し。C_OWN_2 の競合解消の前提。TLA+ で検査） |
| C_BR_6 | S+L | 1 台の 2 セッションが同じイベント（Origin と Sequence が同じ）を運んでも、ルーターへは 1 回だけ、primary から来たものとして渡す。片方だけが運んだイベントも渡す。重複の除去は 2 本が重なった後だけで、1 本だけのセッションは同じ番号の繰り返しも渡す（相手の再起動で Id が戻る場合） | `BridgeService.DeliverAsync`（`DispatchGate` で 1 台ずつ直列）, `RecentEventKeys`（5 秒、4096 件） | `TheSameEventOnBothSessions_IsDeliveredOnce`, `AnEventOnlyTheStandbyCarries_IsDelivered_AsComingFromThePrimary`, `ASingleSession_DeliversRepeatedSequences` |
| C_BR_7 | S+L | primary が失われると待機が primary に昇格し（1009）、その ID はルーターから一度も外れない（`HasPeer` は true のまま。G3 はこの経路では起きない）。古い primary の `PeerDetached` は、昇格前に始まった配送が終わってから発火する。待機が失われても primary はそのままで、`PeerDetached` は出ない（1003 StandbyLost）。Lost の primary に新しいセッションが来たときに生きた待機があれば、待機を昇格し、新しいセッションが待機になる | `BridgeService.OnPumpCompleted` / `AttachPeer` → `Promote` → `PacketRouter.ReplacePeer`, `FinishDetachAsync` の barrier | `PrimaryLoss_PromotesTheStandby_BeforePeerDetached`, `PeerDetached_ForAPromotedPrimary_WaitsForTheDeliveryInProgress`, `StandbyLoss_KeepsThePrimary_AndRaisesNoPeerDetached`, `ANewSession_ReplacesALostPrimary_ByPromotingTheLiveStandby`, `Shutdown_DisposesAnOwnedStandby`, `PacketRouterTests.ReplacePeer_SwapsTheInstance_WithoutTheIdEverBeingUnregistered`, `ReplacePeer_LeavesAnotherInstance_InPlace`, `ReplacePeer_RefusesADifferentId`, `BridgeDiagnosticsTests.PrimaryLoss_IsLoggedAsPumpCompleted_ThenThePromotion`, `ALostPrimaryReplacedWhileAStandbyIsLive_IsLoggedAsReplaced_ThenThePromotion`, `StandbyLoss_IsLoggedAsStandbyLost` |
| C_LEG_1 | S | MWB の相手の ID は HandshakeAck の Src（MWB が自分の ID を入れる）。こちらの Ack の Src は自機 ID（MWB はこれを相手の ID として保存し、入力の `Des` と比べる）。Ack に Src も名前も無いときだけ Handshake の値を使う。相手の ID が自機 ID と同じなら Reflected | `LegacyHandshake.PerformClientAsync` / `PerformServerAsync` | `LegacyHandshakeTests.AnMwbPeer_IsKnownByTheSrcOfItsAck_NotTheRandomSrcOfItsHandshake`, `ThisHostsAck_CarriesItsOwnMachineId_LikeMwbsAckDoes`, `AnAckWithoutSrcOrName_FallsBackToTheHandshake` |
| C_LEG_2 | S | ハンドシェイク後にこちらが書くパケット（Hello、Heartbeat、入力、クリップボードの枠）の Id は 0 にならず、続けて張った 2 セッションでも MWB の「最近の 50 個」と重ならない。Id はプロセス全体の連番で、起点は乱数 | `LegacyPacketIds.Next`（`LegacyPeer` の全送信） | `LegacyPacketIdTests.EveryPacketOfTwoSessionsInARow_PassesMwbsRecentIdCheck`, `TheModel_DropsAnIdItProcessedRecently_AndZero` |
| C_RT_1 | L | 自マシン宛 / ブロードキャストのリモートイベントは、ローカルへちょうど 1 回配送される | `PacketRouter.DispatchRemoteAsync` 末尾の `DeliverLocal` | `DispatchRemote_AddressedToSelf_IsDeliveredLocallyAndNotForwarded`, `DispatchRemote_Broadcast_IsDeliveredLocallyAndForwarded` |
| C_RT_2 | S | 他ピア宛のイベントはローカルへ配送しない | 同上（宛先分岐） | `DispatchRemote_ForAnotherPeer_IsNotDeliveredLocally` |
| C_RT_3 | S | ローカル配送が例外を投げても転送は止まらず、例外は外へ漏れない | 同上（try/catch） | `DispatchRemote_ThrowingLocalSink_StillForwardsAndDoesNotThrow` |
| C_RT_4 | S | `MachineFocusEvent` は入口座標への絶対移動として注入される。他の入力はそのまま | `RemoteInputDelivery.Deliver`、受信は `NativeEventCodec` | `RemoteInputDeliveryTests.*`, `NativeEventCodecTests.EveryEventType_IsKnownToTheDecoder` |
| C_MAT_1 | S | 自マシンと None は配置しない。自マシンが無ければ (0,0) に置く | `MatrixStore.EnsurePeer` 規則 1–2 | `SelfAndNone_AreIgnored`, `FirstPeer_AnchorsSelfAndTakesFirstEmptySlot` |
| C_MAT_2 | S | 既に配置済みの ID は動かさない（ユーザー配置を尊重） | 規則 3 | `AlreadyPlacedPeer_IsLeftWhereTheUserPutIt` |
| C_MAT_3 | L | 新しい ID で再接続した同名ピアは、元のスロットをそのまま引き継ぐ | 規則 4 | `ReconnectWithNewId_ReplacesSameNamedSlotInPlace` |
| C_MAT_4 | S/L | 名前無し・未接続の幽霊スロットは再利用するが、接続中・名前付きのスロットは奪わない | 規則 5 | `LegacyNamelessGhost_IsReusedBeforeAFartherEmptySlot`, `ConnectedNamelessPeer_IsNotEvicted`, `OfflineNamedPeer_KeepsItsSlot` |
| C_MAT_5 | S | 空きが無ければ NoRoom を返し、何も上書きしない。名前は保存・再読込で残る | 規則 6, `Save`, `Load` | `FullMatrixOfNamedPeers_ReportsNoRoom`, `Names_SurviveReload`, `UserSave_KeepsNamesOfMachinesStillInTheLayout` |
| C_OWN_1 | S | 生きたセッションが無いリモートへは切り替えない（自マシンへは常に可） | `MachineSwitcher.SwitchTo` の到達性ゲート | `OnEdgeHit_UnreachableNeighbour_IsRefused`, `SwitchToIndex_UnreachablePeer_IsRefusedButSelfStillWorks`, `OnRemoteEdgeHit_TowardUnreachablePeer_Stays` |
| C_OWN_2 | S+L | 入力の持ち主のセッションが消え、同じ ID の生きたセッションも無いなら、所有権は自マシンへ戻る。ゲート確認と所有権書き込みの間に切断が挟まっても戻る。前提: 持ち主の ID で再接続が登録されないこと | `SessionLossHandler.OnPeerDetached` → `MachineSwitcher.ReturnLocalIfUnreachable` + `SwitchTo` の確定後再確認 | `SessionLossHandlerTests.OwnerDropping_ReturnsControlToThisMachine`, `NonOwnerDropping_LeavesOwnershipAlone`, `DetachedPeerId_IsWhatTheReturnChecks`, `MachineSwitcherTests.SessionDroppingBetweenCheckAndSwitch_EndsBackOnLocal`, `MachineSwitcherAtomicityTests.ReturnLocalIfUnreachable_OwnerWithoutLiveSession_ReturnsHome` |
| C_OWN_3 | L | リモート画面の端へ押し付けると、隣が自マシンなら戻り、生きた別ピアならそこへ移る。ローカル操作中・EasyMouse 無効・隣無しでは何もしない | `MachineSwitcher.OnRemoteEdgeHit`, `PlaceLocalCursorAtEntry` | `OnRemoteEdgeHit_TowardSelf_ReturnsLocalOntoFacingEdge`, `OnRemoteEdgeHit_TowardAnotherLivePeer_SwitchesWithEntryOnOppositeEdge`, `OnRemoteEdgeHit_NoNeighbour_Stays`, `OnRemoteEdgeHit_WhileLocal_IsIgnored`, `OnRemoteEdgeHit_EasyMouseDisabled_Stays`, `OnEdgeHit_RaisesRemoteEnteredWithEntryPoint` |
| C_OWN_4 | S | ローカルのカーソルは「`HideCursorWhenRemote` が true かつ持ち主が自マシン以外」のときだけ隠れる。切替と切断による戻りがどの順で確定しても、ローカルに居るのに隠れたままにならない（TLA+ F6） | `MachineSwitcher._switchGate` + `ApplyCursorVisibility`（所有権から表示を導出し、変化したときだけ適用） | `MachineSwitcherAtomicityTests.CursorVisibility_FollowsOwnership`, `HideCursorWhenRemoteOff_NeverTouchesTheCursor`, `SwitchRevertedByRecheck_LeavesCursorVisible`, `ReturnRacingTheHide_LeavesCursorVisibleWhileLocal` |
| C_OWN_5 | S | 切断による戻りは、確認した持ち主に対してだけ働く。同じ ID の新セッションが生きている場合（TLA+ F3）や、確認中に別の生きたマシンへ切り替わった場合（G2）は、操作を奪わない | `MachineSwitcher.ReturnLocalIfUnreachable`（`_switchGate` 内で確認と戻しを 1 ステップ） | `MachineSwitcherAtomicityTests.ReturnLocalIfUnreachable_SameIdStillLive_KeepsOwner`, `ReturnLocalIfUnreachable_OtherOwnerOrLocalIds_DoNothing`, `SwitchRacingTheLossCheck_IsNotUndoneByIt`, `SessionLossHandlerTests.LateDetachOfReplacedSession_KeepsHealthyOwner` |
| C_MAT_6 | L | MWB の再接続で古いセッションが後から外れたとき、同名の生きたセッションで配置をやり直す | `SessionLossHandler.OnPeerDetached` | `LiveSessionWithSameName_IsRePlaced`, `LostOrDifferentlyNamedSessions_AreNotRePlaced` |
| C_MAT_7 | S | matrix.json の書き込みは一時ファイル → フラッシュ → 置き換え。失敗しても元のファイルはバイト単位で残り、一時ファイルも残らない。読めない・不正なファイルは時刻付き `.bak` に写してから空で始める（4002 Operation = Read / Write / Backup） | `MatrixFile.TryWrite`, `MatrixFile.Load` | `MatrixFileTests.Write_FailingHalfway_KeepsThePreviousFile_RemovesTheTemp_AndLogsWrite`, `FirstWrite_Failing_CreatesNoFile`, `Load_UnreadableFile_KeepsATimestampedCopyWithTheSameBytes_AndLogsWhereItIs`, `Load_InvalidLayout_IsBackedUpInsteadOfHalfLoaded`（5 ケース）, `Load_WhenTheCopyFails_LogsBoth_AndStillStartsEmpty`, `MatrixStoreDiagnosticsTests.CorruptMatrixFile_StartsEmpty_KeepsACopy_AndLogsAWarningWithBothPaths` |
| C_MAT_8 | S/L | App の保存は編集開始時の改訂番号付き。それ以降に接続で置かれたピアは保存後も残す（同名置き換えは編集で動かした先 → 元のマス → 最初の空き → 外して Dropped に数える）。ユーザーが外したピアは外れたまま。知らない改訂番号（0・負・別インスタンス・履歴 32 件より前）は Stale で何も変えない | `MatrixStore.Save`, `KeepPlacedSince` | `MatrixStoreSaveTests.Save_FromTheCurrentRevision_IsStoredAsSent_WithANewRevision`, `Save_FromBeforeAPeerConnected_KeepsThatPeerInItsSlot`, `Save_FromBeforeAReconnect_PutsTheNewIdWhereTheEditMovedTheOldOne`, `Save_FromBeforeAPeerConnected_WhenTheEditUsedItsSlot_TakesTheFirstEmptySlot`, `Save_FromBeforeAPeerConnected_WithNoRoom_DropsItAndSaysSo`, `Save_FromAnOlderRevision_StillRemovesWhatTheUserRemoved`, `Save_FromAnOlderRevision_WithNothingPlacedSince_IsSaved`, `Save_WithoutAKnownRevision_IsStale_AndChangesNothing`, `Save_WithARevisionFromAnotherInstance_IsStale`, `Save_FromBeyondTheHistory_IsStale_ButFromItsOldestEntryMerges` |
| C_MAT_9 | S+L | 書き込みに失敗した保存はメモリも変えない（WriteFailed）。接続による配置は書き込みに失敗してもメモリに残してセッションを止めず、次の接続で書き直す。書き込み済みで変化が無ければ書き直さない | `MatrixStore.Save`（書いてから反映）, `EnsurePeer` の `_unsaved` | `MatrixStoreSaveTests.Save_WhenTheFileCannotBeWritten_ChangesNothing_SoSavingAgainWorks`, `Placement_WhenTheFileCannotBeWritten_StillPlaces_AndTheNextConnectWritesIt`, `UnchangedPlacement_AfterASuccessfulWrite_DoesNotWriteAgain`, `PeerAttachmentTests.Inbound_UnwritableMatrixFile_KeepsTheSession_AndTheSlotInMemory` |
| C_MAT_10 | S | 1 台は 1 マスだけ。同じ位置の 2 重指定と同じ ID の 2 マスは、IPC でもファイルでも拒否し、一部だけ取り込まない | `MachineMatrix` コンストラクター, `IpcPayloadReader.ReadMatrix` | `MachineMatrixTests.Constructor_RejectsAMachineInTwoSlots`, `WithSlot_PlacingAMachineASecondTime_Throws_AndEmptyCellsMayRepeat`, `IpcPayloadReaderTests.ReadMatrix_TwoSlotsAtOnePlace_Throws_InsteadOfKeepingTheLast`, `ReadMatrix_OneMachineInTwoSlots_Throws`, `MatrixFileTests.Load_InvalidLayout_IsBackedUpInsteadOfHalfLoaded` |
| C_MAT_11 | S+L | `saveMatrix` は必ず Saved / Merged / Stale / Invalid / WriteFailed のどれかを返し、4004 に記録する（Invalid・WriteFailed は Warning）。App は Saved で改訂番号を進め、Merged・Stale では読み込み直し、Invalid・WriteFailed・未知の結果では編集を残して理由を出す | `MatrixIpcHandler`, `MatrixSaveResult.ParsedOutcome`, `MatrixViewModel.SaveAsync` | `MatrixIpcHandlerTests.*`（7 メソッド・18 ケース）, `IpcPayloadReaderTests.SaveMatrix_OverTheWire_KeepsTheRevision`, `MatrixViewModelTests.Save_Saved_TheNextSaveStartsFromTheStoredRevision`, `Save_Merged_ShowsWhatTheServiceStored_IncludingAPcThatConnectedMeanwhile`, `Save_Stale_ReloadsTheLatestLayout_AndAsksToPlaceAgain`, `Save_Invalid_KeepsTheEditsAndShowsTheServicesReason`, `Save_NotStored_KeepsTheEditsAndSaysWhy`（2 ケース） |
| C_MAT_12 | L | 同名の相手が新しい ID で 10 回再接続しても（古いセッションと重なる場合を含む）、自機以外のスロットは 1 つ。古いセッションが生きている間は空きに置いて「待ち」にし、名前のスロットが空いたら 1 回だけ移る（`MovedToSameName`、4001 Information）。App の保存で置かれた相手と、行列から外れた相手は待ちを解除する | `MatrixStore.EnsurePeer` 規則 3–5, `_waiting`, `Save`, `Apply` | `MatrixStoreGhostTests.TenReconnectsUnderNewIds_LeaveOneSlot`, `TenOverlappingReconnects_LeaveOneSlot`, `WaitingPeer_MovesOnlyOnce`, `Save_PlacingTheWaitingPeer_StopsItFromMoving`, `WaitingPeer_RemovedFromTheLayout_DoesNotMoveAfterItIsPlacedAgain`, `StaleSave_ThatNeverShowedTheWaitingPeer_LetsItMoveLater`, `SessionLossHandlerTests.OverlappingReconnect_WithTheRealStore_LeavesOneSlot`, `PeerAttachmentTests.Placement_IsLoggedAtItsLevel`（MovedToSameName） |
| C_MAT_13 | S | 同名の置き換えは、読み順 (y, x) で最初の「接続していないマシン」のスロットを使う。接続中のスロットは奪わない | `MatrixStore.EnsurePeer` 規則 4 | `MatrixStoreGhostTests.SameName_TakesTheFirstDisconnectedSlotInReadingOrder`, `LiveSessionsSlot_IsNeverTakenBySameName` |
| C_MAT_14 | S/L | 名前なし・未接続で、最後に見てから 7 日以上たったスロットは、接続時の配置で削除する（4005）。名前付き・接続中・自機のスロットは残す。`LastSeen` は matrix.json に残り、再起動しても数え直さない。`LastSeen` の無い古いファイルは読み込んだ時刻から数え、次の接続でファイルに書く。同じマシンの `LastSeen` は 1 日に 1 回までしか書き直さない。NoRoom ではファイルを書かない | `MatrixStore.EnsurePeer`（古いスロットの削除）, `Touch`, `SeenFor`, コンストラクターの `_unsaved`, `MatrixFile.Load` / `TryWrite` の `LastSeen` | `MatrixStoreGhostTests.NamelessMachinesAwayForTheRetention_AreRemoved_OthersStay`, `NamedConnectedAndSelfSlots_StayHoweverOld`, `ConnectedNamelessMachine_IsSeenWhenAnotherPeerConnects`, `FileWithoutLastSeen_CountsFromLoad`, `LastSeen_SurvivesARestart`, `LastSeen_IsWrittenAtMostOncePerResolution`, `NoRoom_DoesNotRewriteTheFile`, `MatrixFileTests.Write_ThenLoad_KeepsLastSeen`, `FileWithoutLastSeen_LoadsWithNone` |
| C_EDGE_1 | S+L | 端イベントは「外向きに動き、かつ境界上で止まった」ときだけ出す。内向き・境界沿いでは出さない | `RemotePointerAccumulator.Apply` | `RemotePointerAccumulatorTests.*` |
| C_EDGE_2 | L/O | 端は空きマスとセッションの無いマシンを飛ばし、最初に使えるマシン（自機は常に使える）へ移る。折り返さない。使えるマシンが無ければ、飛ばした中で一番近いマシンを Target にして NoLiveNeighbour（Debug）で拒否し、飛ばしたものも無ければ NoNeighbour | `MachineMatrix.FindNeighbour`, `MachineSwitcher.IsUsableNeighbour` / `RefuseEdge` | `MachineMatrixNeighbourTests.FindNeighbour_*`（11 件）, `MachineSwitcherTests.OnEdgeHit_PassesOverAPeerWithoutASession_ToTheLivePeerBehindIt`, `OnEdgeHit_PassesOverAnEmptySlot`, `OnRemoteEdgeHit_PassesOverAPeerWithoutASession_BackToSelf`, `OnRemoteEdgeHit_TowardSelf_ReturnsLocal_WhenReachabilityKnowsOnlyPeers`, `MachineSwitcherDiagnosticsTests.ScreenEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest`, `RemoteEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest` |
| C_EZ_1 | S | Easy Mouse のモードは「環境変数・コマンドラインで固定 > easy-mouse.json > 設定値」で決まる（3060 に出所）。固定のときは App もホットキーも変えられず（3062 Locked）、ファイルも書かない。読めない・不正なファイルは設定値で始め、例外で止まらない（3063 Read） | `EasyMouseSetting` コンストラクター, `TryRead`, `KvmWorker`（`ConfigurationLocks` を大文字小文字を無視して照合） | `EasyMouseSettingTests.NoSavedFile_UsesTheConfiguredMode`, `ASavedMode_BeatsTheConfiguredMode`, `Locked_UsesTheConfiguredMode_RefusesEveryChange_AndWritesNothing`, `AnUnusableFile_FallsBackToTheConfiguredMode_WithAWarning`（7 ケース）, `DefaultPath_IsInTheServiceDataFolder` |
| C_EZ_2 | S+L | App の変更はすぐ効き、保存してから応答する（同じモードでも保存し、3061 は出さない）。知らない名前は拒否する。ホットキーは MWB と同じく Enable と Disable だけを入れ替えて保存し、Ctrl・Shift は変えない。ホットキーの保存が App の変更より後に走っても、新しいモードを古い値で上書きしない。書けなくてもモードはメモリで効く（3063 Write）。端の判定は毎回この持ち主から読む | `EasyMouseSetting.SetFromApp`, `ToggleFromHotkey`, `Save`（`_writeLock` の中でその時点のモードを書く）, `EasyMouseState`（`Func<EasyMouseMode>`） | `EasyMouseSettingTests.AnAppChange_AppliesAtOnce_AndANewInstanceReadsItBack`, `AnAppChangeToTheSameMode_IsSavedWithoutAChangeEvent`, `AnUnknownModeFromTheApp_IsRefused`（4 ケース）, `TheHotkey_SwitchesBetweenEnableAndDisable_AndSavesIt`, `TheHotkey_LeavesCtrlAndShiftAsTheyAre`（2 ケース）, `AHotkeySaveThatRunsAfterAnAppChange_KeepsTheLatestMode`, `AFailedWrite_KeepsTheModeInMemory_WithAWarning`, `EasyMouseStateTests.*` |
| C_EZ_3 | S | App はポーリングで受け取ったモードを Service へ送り返さず、利用者の選択だけを 1 回送る。固定（`LockedSettings` に EasyMouseMode、大文字小文字は問わない）・古い Service（EasyMouseMode が null）・知らないモード・Service 不在では選べない。選択肢は `EasyMouseMode` の全値と同じ順 | `GeneralViewModel.ApplyEasyMouse` / `OnSelectedEasyMouseModeChanged`（`_applyingStatus`、書き込み中は世代番号で古い応答を捨てる）, `EasyMouseModePresentation` | `GeneralViewModelEasyMouseTests.*`（8 メソッド・9 ケース）, `EasyMouseModePresentationTests.Options_OfferEveryEasyMouseModeInEnumOrder` |
| C_UPD_1 | S | トレイが新しい版に入れ替わるのは、Service に新しくつながった後で、Windows Installer の実行中でなく（`Global\_MSIExecute` が無い。開けなくても有れば実行中とみなす）、自分の dll のメタデータの InformationalVersion が起動時に読んだ値と違うときだけ。どちらかが読めなければ入れ替えない。1 回の接続で確かめるのは 1 回 | `InstalledVersionWatch.ServiceConnected` / `ShouldRelaunch` / `NamedMutexExists` / `ReadInformationalVersion`、`TrayHost.RelaunchIfUpdated`（5 秒ごとのポーリング） | `InstalledVersionWatchTests.*`（16 メソッド・18 ケース） |
| C_UPD_2 | S | 1 つのプロセスが入れ替えを試みるのは 1 回だけ（起動に失敗しても繰り返さない）。起動したばかりの版は自分の起動時の値と比べるので、入れ替えを繰り返さない | `InstalledVersionWatch._relaunchRequested`、同じ読み方の値どうしの比較 | `InstalledVersionWatchTests.RelaunchesAtMostOncePerProcess`, `DoesNotRelaunch_WhenTheVersionOnDiskIsUnchanged` |
| C_UPD_3 | S+L | 新しい版は `--replaces-running` 付きで起動し、古い版が単一インスタンスの mutex を放すまで最大 15 秒（`HandOffWait`）待つ。放棄された mutex も取得とみなす。ほかの起動は待たない。設定画面を開いていなければ `--autostart` も付け、見た目を引き継ぐ。起動できたときだけ古い版は通常の終了処理で終わる。exe 以外（`dotnet otak-kvm.dll` など）から動いているときは起動せず、パスを含まない記録を 1 件残す | `AppLaunch.InstanceWait` / `TryAcquireInstance` / `RelaunchArguments` / `IsAppHost` / `TryStartReplacement`、`App.RelaunchForUpdate` | `AppLaunchTests.TryAcquireInstance_*`（5 件）, `InstanceWait_WaitsOnlyForAHandOffFromTheReplacedTray`, `RelaunchArguments_HandOffAndKeepWhetherTheWindowWasOpen`, `IsAppHost_OnlyForThisAppsOwnExe`, `TryStartReplacement_UnderAnotherHost_StartsNothingAndLogsOnce` |
| C_UPD_4 | S | 版はファイルそのもののメタデータから読む。読み込み済みの dll がインストーラーに置き換えられた後は、置き換えた版の値を返す（同じプロセスの `FileVersionInfo` は読み込み済みの版を返す。テストはこの前提も確かめる）。アセンブリでないファイルは null。起動したばかりなら、実行中のアセンブリの InformationalVersion（コミット付き）と同じ。MSI は更新で Service を止めて起動し直す（これが確認のきっかけ） | `InstalledVersionWatch.ReadInformationalVersion`（`PEReader` と `MetadataReader`）、Product.wxs の `ServiceControl Stop="both" Start="install"` | `InstalledVersionWatchTests.ReadsTheBuildAnInstallerPutInPlace_NotTheOneThisProcessLoaded`, `ReadInformationalVersion_OfAFileThatIsNotAnAssembly_IsNull`, `TheVersionReadFromDisk_IsTheRunningInformationalVersion`, `AppLaunchTests.AnInstall_StopsAndStartsTheService_WhichArmsTheTraysVersionCheck` |

## 3. 検出証拠（fail-before / ミューテーション）

### 3.1 fail-before（修正前コードでの再現）

| 契約 | 方法 | 結果 |
|---|---|---|
| C_REC_1, C_REC_2 | 修正前の `LegacyPeer` / `LegacyReconnector` で `LegacyConnectionResetTests`（RST を出すプロキシ）を実行 | 修正前 FAIL → 修正後 PASS |
| C_LEG_1 | #46 の修正前の `LegacyHandshake` で新しいテスト 3 件を実行 | 修正前 FAIL → 修正後 PASS |
| C_LEG_2 | 修正前の `LegacyPeer`（制御パケットの Id 0、入力はセッションごとに 1 から）で `EveryPacketOfTwoSessionsInARow_PassesMwbsRecentIdCheck` を実行 | 修正前 FAIL（session 1: Id 0 is dropped as a repeat）→ 修正後 PASS |
| C_BR_3, C_BR_6, C_BR_7 | 修正前の `BridgeService` で新しいテスト 11 件を実行 | 10 件 FAIL（Peer 0x00000007 is already attached）→ 修正後 PASS。`ASingleSession_DeliversRepeatedSequences` は修正前から PASS（重複除去が 1 本のセッションに効かないことを守る回帰テスト） |
| その他 | 修正前はテスト自体がコンパイルできない（新 API）ため、コンパイル失敗は検出に数えない。代わりに §3.2 のミューテーションで「元の欠陥を再注入すると落ちる」ことを確認した | §3.2 |

### 3.2 代表ミューテーション（2026-10-07、リポジトリのコピー上で実施）

種別: S = 安全性、L = 進行（Liveness）、O = 観測性（ログ呼び出しのみ）。

#### 第 1 ラウンド（`_switchGate` 導入前の古いツリー）

- 当時の作業ツリーのコピー（193 ファイル）で実施。その後 `MachineSwitcher`（M11, M12, M18, M19）と `SessionLossHandler`（M13）は変更されており、第 1 ラウンドの結果は再実行していない。
- ベースライン 280/280、終了後の再実行 280/280。復元は 193 ファイルの SHA-256 一致で確認。
- 25 件中 18 件 KILLED、7 件 SURVIVED、コンパイルエラー 0、タイムアウト 0。
- 撃墜したテストは、どれもミューテーションを入れたまま単独で再実行し、再現を確認した。

| ID | 種別 | 注入した欠陥 | 結果 | 検出したテスト | 契約 |
|---|---|---|---|---|---|
| M1 | L | ポンプ終了を通知しない | KILLED | `PeerWhoseIncomingCompletes_IsAutoDetachedFromRouter` ほか 3 件 | C_BR_1 |
| M2 | S | `RemovePeer` をインスタンス確認なしの ID 削除にする | KILLED | `RemovePeer_ByInstance_DoesNotEvictNewerPeerWithSameId` | C_BR_2 |
| M3 | S | 生きている同 ID セッションも置き換える | SURVIVED → テスト追加後の第 2 ラウンドで KILLED | — | C_BR_3 |
| M4 | L | ポンプ終了時にルーターから外さない | KILLED | `PeerWhoseIncomingCompletes_IsAutoDetachedFromRouter`, `AfterAutoDetach_SameIdCanReattach` | C_BR_1 |
| M5 | L | `disposeOnDetach` でも dispose しない | KILLED | `OwnedPeer_IsDisposedOnAutoDetach` | C_BR_4 |
| M6 | L | 再接続器の dispose ガードを外す | SURVIVED（冗長な防御。`DisposeAsync` が例外を投げないことは M7a のテストが保証） | — | C_REC_1 |
| M7a | L | `DisposeAsync` のベストエフォート捕捉を外す | KILLED | `DisposeAsync_AfterConnectionReset_DoesNotThrow` | C_REC_2 |
| M7a2 | L | ポンプ待機の catch-all を外す | SURVIVED（ポンプが自分で例外を握る設計のため到達しない） | — | C_REC_2 |
| M7b | L | `DisposeAsync` の冪等ガード（CAS）を外す | SURVIVED（等価と判断。§3.3） | — | C_REC_2 |
| M8 | S/L | 同名置き換え規則を削除 | KILLED | `ReconnectWithNewId_ReplacesSameNamedSlotInPlace`, `Names_SurviveReload` | C_MAT_3 |
| M9 | L | 幽霊スロット再利用を削除 | KILLED | `LegacyNamelessGhost_IsReusedBeforeAFartherEmptySlot` | C_MAT_4 |
| M10 | S | 再利用時に接続中かを見ない | KILLED | `ConnectedNamelessPeer_IsNotEvicted` | C_MAT_4 |
| M11 | S | 切替前の到達性ゲートを外す | KILLED | `OnEdgeHit_UnreachableNeighbour_IsRefused` ほか 2 件 | C_OWN_1 |
| M12 | S | 確定後の再確認を外す | KILLED | `SessionDroppingBetweenCheckAndSwitch_EndsBackOnLocal` | C_OWN_2 |
| M13 | L | 持ち主切断で所有権を戻さない | KILLED | `OwnerDropping_ReturnsControlToThisMachine` | C_OWN_2 |
| M14 | L | ローカル配送を呼ばない | KILLED | `DispatchRemote_AddressedToSelf_...`, `DispatchRemote_Broadcast_...` | C_RT_1 |
| M15 | S | 他ピア宛もローカル配送する | KILLED | `DispatchRemote_ForAnotherPeer_IsNotDeliveredLocally` | C_RT_2 |
| M16 | L | 端イベントを出さない | KILLED | `MoveOutwardOntoBoundary_ReportsThatEdgeAndClamps`（4 ケース） | C_EDGE_1 |
| M17 | S | 外向き判定を外す | KILLED | `SlidingAlongBoundary_ReportsNoEdge` | C_EDGE_1 |
| M18 | S | ローカル操作中の無視ガードを外す | KILLED | `OnRemoteEdgeHit_WhileLocal_IsIgnored` | C_OWN_3 |
| M19 | L | 隣が自マシンでも戻らない | KILLED | `OnRemoteEdgeHit_TowardSelf_ReturnsLocalOntoFacingEdge` | C_OWN_3 |
| M20 | S | `MachineFocusEvent` を変換しない | KILLED | `FocusHandoff_BecomesAbsoluteMoveToEntryPoint` | C_RT_4 |
| M21 | L | `InputEngine` がリモート端で switcher を呼ばない | SURVIVED（Win32 フック依存でテスト不可。§5） | — | C_OWN_3 |
| M22a | S | `KvmWorker` で `router.DeliverLocal` を代入しない | SURVIVED（合成ルート未テスト。§5） | — | C_RT_1 |
| M22b | S | `KvmWorker` で `PeerDetached` を購読しない | SURVIVED（合成ルート未テスト。§5） | — | C_OWN_2 |

第 1 ラウンドのスコア: S 8/11（72.7%）、L 9/13（69.2%）。

#### 第 2 ラウンド（F3/F6/G2 修正後のツリー）

- 修正後の作業ツリーの新しいコピー（270 ファイル）で実施。ベースライン Input 73/73、Service 91/91、Bridge 20/20、ビルド警告 0。
- 11 件中 9 件 KILLED、2 件 SURVIVED、コンパイルエラー 0、タイムアウト 0。各 KILLED は、ミューテーションを入れたまま撃墜テストを単独で再実行して再現を確認した。復元は 270 ファイルの SHA-256 一致で確認。
- M30 は生存したため、ログを検証するテストを追加し、別のコピーで再注入した（下表の「再試験」）。

| ID | 種別 | 注入した欠陥 | 結果 | 検出したテスト | 契約 |
|---|---|---|---|---|---|
| M3（再実行） | S | `AttachPeer` で生きている同 ID セッションも置き換える | KILLED | `AttachPeer_LiveSessionWithSameId_IsNotReplaced` | C_BR_3 |
| M23 | S | `SwitchTo` の `lock (_switchGate)` を外す | KILLED（単独 5/5 回失敗、無変更では 0/5） | `ReturnRacingTheHide_LeavesCursorVisibleWhileLocal`, `SwitchRacingTheLossCheck_IsNotUndoneByIt` | C_OWN_4, C_OWN_5 |
| M24 | S | `ReturnLocalIfUnreachable` の `lock` を外す（本体は残す） | KILLED（単独 5/5 回失敗、無変更では 0/5） | `SwitchRacingTheLossCheck_IsNotUndoneByIt` | C_OWN_5 |
| M25 | L | 戻す前の `IsReachable(id)` 確認を外す | KILLED | `ReturnLocalIfUnreachable_SameIdStillLive_KeepsOwner`, `LateDetachOfReplacedSession_KeepsHealthyOwner` ほか 1 件 | C_OWN_2, C_OWN_5 |
| M26 | S | 「観測した持ち主か」の確認を外す | KILLED | `ReturnLocalIfUnreachable_OtherOwnerOrLocalIds_DoNothing`, `NonOwnerDropping_LeavesOwnershipAlone` | C_OWN_5 |
| M27 | L | 常に戻さない（`return false`） | KILLED | `ReturnLocalIfUnreachable_OwnerWithoutLiveSession_ReturnsHome`, `OwnerDropping_ReturnsControlToThisMachine` ほか 1 件 | C_OWN_2 |
| M28 | S | カーソル表示を旧方式（遷移ごとに隠す・戻ると表示）に戻す | SURVIVED（等価と判断。§3.3） | — | C_OWN_4 |
| M28b | S | `_cursorHidden` を無視し毎回 Win32 を呼ぶ | KILLED | `CursorVisibility_FollowsOwnership`, `HideCursorWhenRemoteOff_NeverTouchesTheCursor` | C_OWN_4 |
| M29 | S | `HideCursorWhenRemote` を無視する | KILLED | `HideCursorWhenRemoteOff_NeverTouchesTheCursor` | C_OWN_4 |
| M30 | O | 戻したかどうかに関係なく 3020 を記録する | SURVIVED → 再試験で KILLED | `SessionLossReturn_IsLoggedOnlyWhenControlCameBack`（2 件記録され、1 件の期待に反して失敗） | [LOGGING.md](LOGGING.md) 3020 |
| M30c（再試験で追加） | O | 戻しても 3020 を記録しない | KILLED | `SessionLossReturn_IsLoggedOnlyWhenControlCameBack`（0 件で失敗） | 同上 |
| M30b | L | `ReturnLocalIfUnreachable` を呼ばない | KILLED | `OwnerDropping_ReturnsControlToThisMachine`, `DetachedPeerId_IsWhatTheReturnChecks` | C_OWN_2 |

M30・M30c の再試験は、どちらもアサーション失敗による検出（コンパイル失敗ではない）。テストを追加した本体ツリーでは 400/400 が成功した。

#### #12 matrix 保存（2026-10-12、作業ツリー上）

- 作業ツリーに 1 件ずつ注入し、該当プロジェクトをビルドして matrix 関連テスト（Core 13 件、Service 95 件、App 26 件）を流し、元に戻した。
- 28 件すべて KILLED。コンパイルエラー 0。どれもアサーション失敗による検出。
- 当初の 1 件（改訂番号の読み取り）は注入先の文字列が合わず適用されなかったため、2 件（R1・R2）に分けて入れ直した。
- 上の累計スコアには含めない（ツリーも選び方も違うため）。

| ID | 種別 | 注入した欠陥 | 検出したテスト（代表） | 契約 |
|---|---|---|---|---|
| X1 | S | `MachineMatrix` が同じ ID の 2 マスを受け入れる | `Constructor_RejectsAMachineInTwoSlots`, `WithSlot_PlacingAMachineASecondTime_Throws_AndEmptyCellsMayRepeat` | C_MAT_10 |
| X2 | S | 改訂番号を見ず、常に送られたとおり保存する | 11 件（`Save_FromBeforeAPeerConnected_KeepsThatPeerInItsSlot`, `Save_WithoutARevision_IsStale_AndChangesNothing` ほか） | C_MAT_8 |
| X3 | S | 書く前にメモリへ反映する | `Save_WhenTheFileCannotBeWritten_ChangesNothing_SoSavingAgainWorks`, `Save_WhenTheFileCannotBeWritten_IsWriteFailed_AndLoggedAsAWarning` | C_MAT_9 |
| X4 | S | 再接続による置き換えを、編集で動かした先に置かない | `Save_FromBeforeAReconnect_PutsTheNewIdWhereTheEditMovedTheOldOne` | C_MAT_8 |
| X5 | S | 編集で空いた元のマスに戻さない | `Save_FromAnOlderRevision_StillRemovesWhatTheUserRemoved` | C_MAT_8 |
| X6 | S | 最初の空きマスを使わない | `Save_FromBeforeAPeerConnected_WhenTheEditUsedItsSlot_TakesTheFirstEmptySlot` | C_MAT_8 |
| X7 | S | ユーザーが外したピアも戻す（元の配置にいた ID を除かない） | `Save_FromAnOlderRevision_StillRemovesWhatTheUserRemoved`, `Save_FromBeyondTheHistory_IsStale_ButFromItsOldestEntryMerges` | C_MAT_8 |
| X8 | O | 外しただけ（Kept 0、Dropped 1）なら Merged にしない | `Save_FromBeforeAPeerConnected_WithNoRoom_DropsItAndSaysSo` | C_MAT_8 |
| X9 | S | 書けなかった配置を次の接続で書き直さない | `Placement_WhenTheFileCannotBeWritten_StillPlaces_AndTheNextConnectWritesIt`, `Inbound_UnwritableMatrixFile_KeepsTheSession_AndTheSlotInMemory` | C_MAT_9 |
| X10 | S | 変わらない配置を毎回書き直す | `UnchangedPlacement_AfterASuccessfulWrite_DoesNotWriteAgain` | C_MAT_9 |
| X11 | S | 履歴を 1 件多く残す | `Save_FromBeyondTheHistory_IsStale_ButFromItsOldestEntryMerges` | C_MAT_8 |
| X12 | S | 一時ファイルを使わず元のファイルに直接書く | `Write_FailingHalfway_KeepsThePreviousFile_RemovesTheTemp_AndLogsWrite` | C_MAT_7 |
| X13 | S | 読めないファイルを `.bak` に写さない | 8 件（`Load_UnreadableFile_KeepsATimestampedCopyWithTheSameBytes_AndLogsWhereItIs`, `Load_InvalidLayout_IsBackedUpInsteadOfHalfLoaded` ほか） | C_MAT_7 |
| X14 | S | 失敗した書き込みの一時ファイルを消さない | `Write_FailingHalfway_KeepsThePreviousFile_RemovesTheTemp_AndLogsWrite` | C_MAT_7 |
| X15 | S | ファイルの同じ位置の 2 重指定を受け入れる | `Load_InvalidLayout_IsBackedUpInsteadOfHalfLoaded` | C_MAT_10 |
| X16 | S | IPC の同じ位置の 2 重指定を受け入れる（後の方を採用） | `ReadMatrix_TwoSlotsAtOnePlace_Throws_InsteadOfKeepingTheLast`, `Save_MalformedLayout_IsInvalid_WithTheReason_AndChangesNothing` | C_MAT_10 |
| R1 | S | 送られた改訂番号を常に 0 として読む | `SaveMatrix_OverTheWire_KeepsTheRevision`, `Save_FromTheRevisionItRead_IsSaved_AndLogged` ほか 2 件 | C_MAT_11 |
| R2 | S | JSON の null の改訂番号を 0 として扱わない | `ReadMatrixRevision_Missing_IsZero`（null のケース） | C_MAT_11 |
| X17 | O | WriteFailed を Information で記録する | `Save_WhenTheFileCannotBeWritten_IsWriteFailed_AndLoggedAsAWarning` | C_MAT_11 |
| X18 | O | Invalid に理由を入れない | `Save_MalformedLayout_IsInvalid_WithTheReason_AndChangesNothing`（7 ケース） | C_MAT_11 |
| X19 | S | `ArgumentException` を Invalid として返さない（RPC エラーになる） | `Save_MalformedLayout_IsInvalid_WithTheReason_AndChangesNothing`, `Save_WithoutParameters_IsInvalid` | C_MAT_11 |
| X20 | S | 結果名を大文字小文字を無視して読む | `Outcome_IsReadByExactName_AndAnUnknownOneIsNotTakenForAnother` | C_MAT_11 |
| A1 | L | Merged の後に読み込み直さない | `Save_Merged_ShowsWhatTheServiceStored_IncludingAPcThatConnectedMeanwhile` | C_MAT_11 |
| A2 | O | Stale の後に、置き直すよう伝えない | `Save_Stale_ReloadsTheLatestLayout_AndAsksToPlaceAgain` | C_MAT_11 |
| A3 | L | Stale の後に読み込み直さない | `Save_Stale_ReloadsTheLatestLayout_AndAsksToPlaceAgain` | C_MAT_11 |
| A4 | S | App が改訂番号 0 を送る | 4 件（`Save_Saved_TheNextSaveStartsFromTheStoredRevision` ほか） | C_MAT_11 |
| A5 | L | Saved の後に改訂番号を進めない | `Save_Saved_TheNextSaveStartsFromTheStoredRevision` | C_MAT_11 |
| A6 | S | 読み込んだ改訂番号を覚えない | 3 件（`Save_Merged_ShowsWhatTheServiceStored_IncludingAPcThatConnectedMeanwhile` ほか） | C_MAT_11 |

`Flush(true)` だけを外す欠陥は、テストでは観測できない（電源断を模擬しない）ため注入していない。X12 は一時ファイルとフラッシュをまとめて外したもの。

#### #11 幽霊スロット（2026-10-12、作業ツリー上）

- 作業ツリーに 1 件ずつ注入し、該当プロジェクトをビルドして関連テスト（Core `MachineMatrix*` 20 件、Input `MachineSwitcher*` 38 件、Service の matrix・切断・配置ログ 69 件）を流し、元に戻した。
- 最初の実行では 28 件中 26 件が KILLED、2 件（S2・G14）が SURVIVED。どちらもテストの不足だったので、テストを 1 件ずつ足して同じ欠陥を入れ直し、2 件とも KILLED になった（下表は入れ直した後の結果）。コンパイルエラー 0。どれもアサーション失敗による検出。
  - S2: 既存のテストはどれも到達判定が自機に true を返していた。本番の判定（`router.HasPeer`）は自機に false を返すので、自機を「使える」から外すと、リモートから自機へ戻れなくなる
  - G14: 待ちの相手が行列から外れても待ちが残る欠陥。外れた後に普通の新しい相手として置かれ、別の同名セッションの待ち先が空いたときにだけ表に出る
- 累計スコアには含めない（ツリーも選び方も違うため）。

| ID | 種別 | 注入した欠陥 | 検出したテスト（代表） | 契約 |
|---|---|---|---|---|
| K1 | S | `FindNeighbour` が使えるかを問わない | 4 件（`FindNeighbour_PassesOverAMachineThatIsNotUsable_AndNamesIt` ほか） | C_EDGE_2 |
| K2 | L | 空きマスで探索をやめる | `FindNeighbour_PassesOverEmptyCells_WithoutNamingThem` | C_EDGE_2 |
| K3 | O | 飛ばした中で一番遠いマシンを名乗る | `FindNeighbour_NothingUsableBeyond_ReturnsNone_AndNamesTheNearestSkipped` | C_EDGE_2 |
| K4 | S | 探索を出発点のマス自身から始める | 9 件（`FindNeighbour_AllUsable_SkipsNothing` ほか） | C_EDGE_2 |
| K5 | S | 上方向を下向きに進む | `FindNeighbour_WalksColumns_TheSameWay` | C_EDGE_2 |
| S1 | S | 行列にいるマシンをすべて使えるとする | 6 件（`OnEdgeHit_PassesOverAPeerWithoutASession_ToTheLivePeerBehindIt` ほか） | C_EDGE_2 |
| S2 | L | 自機を使えるマシンに含めない | `OnRemoteEdgeHit_TowardSelf_ReturnsLocal_WhenReachabilityKnowsOnlyPeers`（追加） | C_EDGE_2 |
| S3 | O | 飛ばしたマシンがあっても NoNeighbour で拒否する | `ScreenEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest`, `RemoteEdgeWithOnlyOfflinePeersBeyond_IsRefusedAtDebug_NamingTheNearest` | C_EDGE_2 |
| S4 | O | NoLiveNeighbour の Target を空にする | 同上 2 件 | C_EDGE_2 |
| S5 | O | NoLiveNeighbour を Information で出す | 同上 2 件 | C_EDGE_2 |
| G1 | S | ちょうど 7 日のスロットを残す（`<=`） | `NamelessMachinesAwayForTheRetention_AreRemoved_OthersStay` ほか 2 件 | C_MAT_14 |
| G2 | S | 名前付きのスロットも消す | `NamedConnectedAndSelfSlots_StayHoweverOld` | C_MAT_14 |
| G3 | S | 接続中のマシンを未接続として扱う | `ConnectedNamelessMachine_IsSeenWhenAnotherPeerConnects`, `NamedConnectedAndSelfSlots_StayHoweverOld` | C_MAT_14 |
| G4 | L | 接続中のマシンの `LastSeen` を更新しない | `ConnectedNamelessMachine_IsSeenWhenAnotherPeerConnects` | C_MAT_14 |
| G5 | S | ちょうど 1 日では `LastSeen` を書き直さない（`<=`） | `LastSeen_IsWrittenAtMostOncePerResolution` | C_MAT_14 |
| G6 | S | 接続のたびに `LastSeen` を書き直す | `LastSeen_IsWrittenAtMostOncePerResolution`, `MatrixStoreSaveTests.UnchangedPlacement_AfterASuccessfulWrite_DoesNotWriteAgain` | C_MAT_14 |
| G7 | L | `LastSeen` の無い古いファイルに時刻を書き足さない | `LastSeen_SurvivesARestart` | C_MAT_14 |
| G8 | S | 同名のスロットを読み順の逆から探す | `SameName_TakesTheFirstDisconnectedSlotInReadingOrder` | C_MAT_13 |
| G8b | S | 同名のスロットを辞書の順（順序なし）で探す | `SameName_TakesTheFirstDisconnectedSlotInReadingOrder` | C_MAT_13 |
| G9 | S | 接続中の同名スロットも奪う | 7 件（`LiveSessionsSlot_IsNeverTakenBySameName` ほか） | C_MAT_13 |
| G10 | L | 同名のスロットが全部生きていても待ちにしない | 4 件（`TenOverlappingReconnects_LeaveOneSlot`, `SessionLossHandlerTests.OverlappingReconnect_WithTheRealStore_LeavesOneSlot` ほか） | C_MAT_12 |
| G11 | S | 移った後も待ちに残す | `WaitingPeer_MovesOnlyOnce` | C_MAT_12 |
| G12 | S | App の保存で置かれても待ちを解除しない | `Save_PlacingTheWaitingPeer_StopsItFromMoving` | C_MAT_12 |
| G13 | L | App の保存で待ちをすべて解除する | `StaleSave_ThatNeverShowedTheWaitingPeer_LetsItMoveLater` | C_MAT_12 |
| G14 | S | 行列から外れた相手の待ちを解除しない | `WaitingPeer_RemovedFromTheLayout_DoesNotMoveAfterItIsPlacedAgain`（追加） | C_MAT_12 |
| G15 | S | 移った相手の古い名前を残す | `TenOverlappingReconnects_LeaveOneSlot` | C_MAT_12 |
| G16 | S | 自機のスロットも幽霊として消す | `FileWithoutLastSeen_CountsFromLoad`, `LastSeen_SurvivesARestart`, `NamedConnectedAndSelfSlots_StayHoweverOld` | C_MAT_14 |
| F1 | L | ファイルの `LastSeen` を読まない | `MatrixFileTests.Write_ThenLoad_KeepsLastSeen` ほか 2 件 | C_MAT_14 |
| F2 | L | `LastSeen` をファイルに書かない | `MatrixFileTests.Write_ThenLoad_KeepsLastSeen` ほか 3 件 | C_MAT_14 |

#### #48 Easy Mouse のモード（2026-10-13、作業ツリー上）

- 作業ツリーに 1 件ずつ注入し、該当プロジェクトをビルドして関連テスト（Service `EasyMouseSettingTests` 22 件、App `GeneralViewModelEasyMouse*` 9 件）を流し、元に戻した。
- 5 件中 5 件 KILLED。`if (false)` の形で入れた 2 件は、到達しないコードの警告（`TreatWarningsAsErrors`）でビルドが止まったので、警告の出ない形に書き直して入れ直した（下表は入れ直した後の結果）。
- 累計スコアには含めない（ツリーも選び方も違うため）。

| ID | 種別 | 注入した欠陥 | 検出したテスト（代表） | 契約 |
|---|---|---|---|---|
| E1 | S | ホットキーが Ctrl・Shift も Disable にする（以前の動作） | `TheHotkey_LeavesCtrlAndShiftAsTheyAre`（2 ケース） | C_EZ_2 |
| E2 | S | App の変更で固定を確かめない | `Locked_UsesTheConfiguredMode_RefusesEveryChange_AndWritesNothing` | C_EZ_1 |
| E3 | L | 保存したモードを読まない | 11 件（`AnUnusableFile_FallsBackToTheConfiguredMode_WithAWarning` ほか） | C_EZ_1 |
| E4 | S | ポーリングで受け取ったモードも Service へ送る（`_applyingStatus` を見ない） | `Refresh_ShowsTheServiceMode_WithoutSendingItBack`, `AModeChangedElsewhere_ClearsTheNoteOfTheLastChange` | C_EZ_3 |
| E5 | S | App が固定を確かめない | `ALockedSetting_ShowsTheModeButCannotBeChanged`（2 ケース） | C_EZ_3 |

#### #50 トレイの入れ替え（2026-10-13、作業ツリー上）

- 作業ツリーに 1 件ずつ注入し、App のテストのうち `InstalledVersionWatchTests` と `AppLaunchTests`（49 件）を流し、元に戻した（`git diff` に注入は残っていない）。
- 6 件中 6 件 KILLED。U6 は実機で見つけた D12 の後に加え、`InstalledVersionWatchTests`（18 件）だけを流した。U2 は最初、フィールドを使わない形で入れたため未使用フィールドの警告（CS0414、`TreatWarningsAsErrors`）でビルドが止まった。警告の出ない形に書き直して入れ直した（下表は入れ直した後の結果）。
- 累計スコアには含めない。

| ID | 種別 | 注入した欠陥 | 検出したテスト（代表） | 契約 |
|---|---|---|---|---|
| U1 | L | 版を比べず、常に「同じ」とみなす | 5 件（`Relaunches_WhenTheVersionOnDiskChanged_AfterAServiceConnection`, `SameVersionWithAnotherCommit_IsANewBuild` ほか） | C_UPD_1 |
| U2 | S | 1 プロセス 1 回の制限を外す | `RelaunchesAtMostOncePerProcess` | C_UPD_2 |
| U3 | S | Windows Installer の実行中も比べる | `WaitsWhileAnInstallationRuns_ThenRelaunches` | C_UPD_1 |
| U4 | L | 引き継ぎで mutex を待たない | `TryAcquireInstance_WaitsForTheReplacedInstanceToRelease` | C_UPD_3 |
| U5 | L | 放棄された mutex を取得とみなさない | `TryAcquireInstance_CountsAMutexAbandonedByADeadInstance` | C_UPD_3 |
| U6 | L | 版を `FileVersionInfo`（OS のローダー経由）で読む（D12 の元の実装） | `ReadsTheBuildAnInstallerPutInPlace_NotTheOneThisProcessLoaded`, `ReadInformationalVersion_OfAFileThatIsNotAnAssembly_IsNull` | C_UPD_4 |

#### 累計スコア

M3 は第 2 ラウンドの結果（KILLED）で 1 回だけ数える。第 1 ラウンドは古いツリーで測ったもので、再実行していない。つまり、累計は 2 つのツリーの結果を混ぜている。

| 種別 | 累計 |
|---|---|
| S（安全性） | 14/17（82.4%）。M8（S/L）は別枠で 1/1 |
| L（進行） | 12/16（75.0%） |
| O（観測性） | 2/2（M30 は再試験後、M30c を含む） |
| 全体 | 29/36（80.6%） |

ミューテーションは代表的な箇所を手で選んだもので、網羅的ではない。スコアは「選んだ欠陥を検出できたか」を示すだけで、テスト全体の強さを示すものではない。

### 3.3 生存ミューテーションへの対応

| ID | 判断 | 根拠 | 残る確認方法 |
|---|---|---|---|
| M3 | 対応済み | テスト `AttachPeer_LiveSessionWithSameId_IsNotReplaced` を追加し、第 2 ラウンドで KILLED。#46 でこのテストは `AttachPeer_SecondLiveSessionWithSameId_BecomesTheStandby`（生きた primary を残し、2 本目を待機にする）に置き換えた。置き換え後の M3 の再注入は未実施 | — |
| M30 | 対応済み | 3020 は `tools/Analyze-KvmDiag.ps1` の `OwnerDroppedWithoutReturn` 判定が読む契約のため、テスト `SessionLossReturn_IsLoggedOnlyWhenControlCameBack` を追加。再試験で M30・M30c とも KILLED | — |
| M6 | 冗長な防御として許容 | 再接続器の dispose ガードを外しても、`DisposeAsync` が例外を投げないことは M7a を検出するテストが保証している | — |
| M7a2 | 到達しないとして許容 | ポンプは自分で例外を捕捉する設計で、ポンプ待機の catch-all に例外が届かない | — |
| M7b | 等価と判断（読解による論証であり、証明ではない） | `LegacyPeer.DisposeAsync` の CAS を外すと後片付けが 2 回走るが、各手順は `BestEffort` で例外を握り、`finally` で必ず完了する。呼び出し側から見える結果（例外なし・完了）は同じで、違いは重複した後片付けと診断ログだけ | 診断ログで `BestEffort` の失敗が多発していないか見る |
| M28 | 等価と判断（読解による論証であり、証明ではない） | `_switchGate` が遷移を直列化するため、旧方式と導出方式で同じ表示・非表示の列になる。F6 の保護はロック側にあり、ロックを外す M23 は F6 のテストで検出される。M23 と M28 を同時に入れた場合は未試験 | — |
| M21, M22a, M22b | 未テストとして残す | Win32 フックと合成ルート（`KvmWorker`）はホスト全体を起動しないと通らない（§5） | 実機手順（§6） |

## 4. TLA+/TLC モデル

詳細・実行方法・反例・実装対応表は [specs/tla/README.md](../specs/tla/README.md)。
以下は **モデルについての結果** であり、C# 実装がモデルに一致することは示していない（Model GREEN / Implementation Conformance は §4.3 のとおり部分的）。

### 4.1 設計どおりの構成（エラー無しを期待）

仕様 md5 `8793f2410d1bbc0865a3edd5e4740e96`、TLC 2.19、Java 11、ワーカー 4。旧版の状態数とは比較できない（ハンドラーとゲートの意味を変えたため）。

| 構成 | 範囲 | 生成 / 異なる状態数 | 結果 |
|---|---|---|---|
| `fixed` | セッション 3、ID 2、予算 4、送受両方向 | 1,746,046 / 421,533 | エラー無し |
| `fixed-outbound-only` | 予算 5、送信側のみ、Liveness 3 種すべて | 1,773,099 / 359,625 | エラー無し |
| `fixed-cursor-atomic` | `fixed` ＋カーソル表示モデル | 1,746,046 / 421,533 | エラー無し |
| `fixed-larger-safety` | セッション 4、ID 3、カーソル表示モデル | 20,826,958 / 4,919,756 | エラー無し |
| `fixed-larger-liveness` | セッション 4、ID 3、予算 3 | 888,594 / 263,635 | エラー無し |
| `fixed-larger-outbound-liveness` | 同上、送信側のみ | 285,705 / 76,786 | エラー無し |

どの構成も `HandlerChecksRegistry=TRUE`（F3 修正に対応）で、`C_OWN_EventuallyReturnsLocal` は Liveness を検査するすべての構成で成立した。
`C_REC_EventuallyReconnects` は送信側のみの構成でだけ成立する。受信側も有効にすると F4 により成立しない（§4.3）。

防御を 1 つだけ外した構成（エラー無しを期待）:

| 構成 | 外した防御 | 結果 |
|---|---|---|
| `redundant-SwitchGateLock`（`-cursor` も） | `_switchGate` | エラー無し |
| `redundant-PostSwitchRecheck` | 確定後の再確認（ゲートあり） | エラー無し |
| `redundant-AtomicCursorEffect` | 所有権から導くカーソル表示（ゲートあり） | エラー無し |

つまり、モデルの上では 3 つの防御のどれか 1 つを外しても安全性は保たれる。理由は、モデルではすべての切断がルーター削除の後に `PeerDetached` をちょうど 1 回出すから。実装には `PeerDetached` を出さない削除経路（`BridgeService.DisposeAsync`、停止時のみ）があり、モデル化していない。再確認を残すのはコードレビューによる判断で、モデルは必要とも不要とも示していない。

### 4.2 欠陥フラグ（違反を期待）

ワーカー 1。操作数は README §6 の最短反例（Liveness は対応する安全性の言い換え `shortest-*` で数えた）。

| フラグ | 違反した性質 | 最短反例 | 対応する契約 / ミューテーション |
|---|---|---|---|
| `DisposeMayKillLoop=TRUE` | `C_REC_EventuallyReconnects` | 5 操作 | C_REC_1 / M6 |
| `AutoDetach=FALSE` | `C_BR_EventuallyDetached` | 5 | C_BR_1 / M1, M4 |
| `InstanceCheckedRemove=FALSE` | `C_BR_NoStaleEviction`, `C_BR_DetachOnce`, `C_BR_UniqueInstance`（受信側有効時） | 10 / 12 / 9 | C_BR_2 / M2 |
| `ReplaceLostOnAttach=FALSE` | `C_REC_EventuallyReconnects` | 8 | C_BR_3 / M3 |
| `ReachabilityGate=FALSE` | `C_OWN_GateAtDecision` | 1 | C_OWN_1 / M11 |
| `ReturnLocalOnDetach=FALSE` | `C_OWN_EventuallyReturnsLocal` | 9 | C_OWN_2 / M13, M27, M30b |
| `PostSwitchRecheck=FALSE`（`SwitchGateLock=FALSE` と同時） | `C_OWN_EventuallyReturnsLocal` | 9 | C_OWN_2 / M12 |
| `InboundDisposeOnDetach=FALSE` | `C_BR_InboundEventuallyDisposed` | 6 | C_BR_4 / M5 |
| `AtomicCursorEffect=FALSE`（`SwitchGateLock=FALSE` と同時） | `C_OWN_CursorMatchesOwner` | 11 | C_OWN_4 / F6 / M23 |
| `HandlerChecksRegistry=FALSE` | `C_OWN_NoSpuriousReturn`（不変条件）、`C_OWN_ReturnOnlyIfUnregistered`（アクション性質） | 11 | C_OWN_5 / F3 / M25 |

非空虚性:
- 18 個の到達性ウィットネスがすべて到達可能。
- `witness-HandlerReturn`（修正後のフラグ）で、ガード付きハンドラーが死んだ未登録の持ち主から操作を戻せることを確認（9 操作）。修正が「何もしない」ことで性質を満たしているのではない。
- `witness-LateDetachKept`（修正後）と `witness-SpuriousReturn`（修正前）は同じ 11 操作で、違いはフラグだけ。ガードが旧来の誤った戻りだけを止めていることを示す。
- `witness-DeadOwner` で Liveness の前提（持ち主が死ぬ）に 7 操作で到達。
- `C_OWN_NoSpuriousReturn` は修正後のフラグではほぼトートロジー。検出力の根拠は修正前フラグで違反することにある。
- `C_REC_SingleLive` を破るフラグはまだ無い（壊れうることをモデル上示せていない）。

### 4.3 モデルが見つけた問題と実装への反映

| ID | 内容 | 対応 |
|---|---|---|
| F1 | 確定後の再確認もゲートも無いと、切断と切替の競合で所有権が死んだ ID に残る | 実装済み（`SwitchTo` の再確認と `_switchGate`）。M12 で検出可能 |
| F2 | ゲートが無い場合、再確認と切断ハンドラーはどちらも必要。ハンドラーはゲートの有無にかかわらず必要 | 両方実装済み |
| F3 | 同じ ID の新セッションに置き換わった後、古いセッションの切断通知で、正常な相手から操作が戻ってしまう | 修正済み: `SessionLossHandler` → `MachineSwitcher.ReturnLocalIfUnreachable`（持ち主確認と `IsReachable` をゲート内で実行）。テスト `LateDetachOfReplacedSession_KeepsHealthyOwner`, `ReturnLocalIfUnreachable_SameIdStillLive_KeepsOwner`。モデル `buggy-HandlerChecksRegistry` |
| F4 | 同じ ID の受信セッションと送信セッションが衝突すると、後の方が拒否される。送信側はつながったまま、ルーティングされずに残る | 送信側が残る点は #7 で修正済み（拒否したセッションは閉じる）。MWB の 2 本の接続は #46 で 2 本目を待機にする（C_BR_3, C_BR_7）。**モデルは未更新**: TLA+ は 1 ID 1 セッションのままで、待機と昇格を表現していない（§7） |
| F5 | dispose 済みセッションが一時的にルーターに残る | 許容（ゲートとハンドラーが耐える）。厳密に禁止するのは仕様変更 |
| F6 | カーソルの表示・非表示が所有権と原子的でないため、ローカルに戻ってもカーソルが消えたままになりうる（`HideCursorWhenRemote` 既定 true） | 修正済み: `_switchGate` 内で `ApplyCursorVisibility` が所有権から表示を導く。テスト `ReturnRacingTheHide_LeavesCursorVisibleWhileLocal`, `CursorVisibility_FollowsOwnership`, `SwitchRevertedByRecheck_LeavesCursorVisible`。モデル `buggy-AtomicCursorEffect` |
| G2 | 切断ハンドラーの「持ち主を読む → 戻す」が 2 段階で、間に入った利用者の切替を取り消しうる | 修正済み: 同じ `lock (_switchGate)` 内で判定と戻しを行う。テスト `SwitchRacingTheLossCheck_IsNotUndoneByIt`（M24 を 5/5 検出）。**TLC では示していない**: モデルのハンドラーは仮定により 1 ステップで原子的なため、この競合を表現できない |
| G3 | 置き換え時、`RemovePeer` と `AddPeer` の間に `HasPeer` が一瞬 false を返しうる | #46 で `PacketRouter.ReplacePeer`（インスタンスを 1 回の CAS で差し替える）を使うようにし、Lost の置き換えと待機の昇格では未登録の瞬間が無くなった。未モデル化 |
| G8 | `_switchGate` はコールバック（`sendRemote`、カーソル移動、`RemoteEntered`、`Switched`、カーソル表示）をまたいで保持される | デッドロック非発生は TLC ではなくコードレビューのみ（§5） |

モデルと実装の対応（ファイル:行）は README §8、モデルの外にある経路は README §9.2 を参照。

## 5. Backward: テストされていない実装（既知のギャップ）

| 箇所 | 内容 | 理由 | 代替の確認方法 |
|---|---|---|---|
| `KvmWorker`（合成ルート） | `router.DeliverLocal` の代入、`PeerDetached` 購読、`isReachable: router.HasPeer` の配線、`CursorCloak` の生成と `setCursorHidden` の配線 | ホスト全体（トランスポート・Win32 フック）を起動しないと通らない | 実機手順（§6） |
| `InputEngine` のリモート端経路 | `ForwardRemoteMouseMove` → `TryRemoteEdgeHit`（100 ms スロットル） | Win32 低レベルフックに依存 | 実機手順（§6） |
| `InputInjector` | `SendInput` 呼び出し | Win32 依存 | 実機手順（§6） |
| `MachineSwitcher._switchGate` のデッドロック非発生 | ロックはコールバック（`sendRemote` = 投げっぱなしの `DispatchLocalAsync`、`SetCursorPos`、`RemoteEntered`）をまたいで保持される | TLA+ はロック保持中のコールバックをモデル化していない。テストは単一ロックの直列化だけを確認 | コードレビュー: どのコールバックも、switcher を呼び返す他コンポーネントのロックを取らない（2026-10-07 時点。`ownership.Switched` の購読者 `InputEngine.OnOwnershipSwitched` も `Volatile` 書き込みのみ）。低レベルフックのスレッドは、他スレッドの切替（ログ書き込みを含む）が終わるまで待つことがある。待ち時間と `LowLevelHooksTimeout` の関係は未測定 |
| `CursorCloak` の見た目の効果（#21） | 隠すウィンドウの位置・スタイル・不透明度、`WM_SETCURSOR` への応答、スレッドをまたぐ要求の順序、失敗のログは `CursorCloakTests` で確認済み。実際のデスクトップでカーソルが消えることは、開発機の SYSTEM でないプロセスでの一時的な確認（2026-10-13）だけで、インストールしたエージェント（SYSTEM、`winsta0\default`）では未確認。後から開いた最前面ウィンドウに覆われると見える（未対応） | 実際の描画は Win32 とデスクトップに依存する。テストのウィンドウは利用者のカーソルを覆わないよう画面の外に置く | 実機手順（§6 手順 7） |
| トレイの配線と実際の入れ替え（#50） | `ServiceConnected` を呼ぶ位置（push 接続の最初の ping の後）、ポーリングからの `TrayHost.RelaunchIfUpdated`、`App.RelaunchForUpdate` の終了処理、`Process.Start` で起動した新しい版が mutex を引き継ぐこと | WPF のトレイ、名前付きパイプの Service、MSI のインストールに依存 | 実機手順（§6 の 10）。2026-10-13 に設定画面を閉じた状態で 1 回確認した: 版 C（0.1.10+15c7128）でトレイを手で起動し直し、版 D（`-Version 0.1.10.1`、同じコミット）を管理者の `msiexec /qb` で上書き（終了コード 0、21:43:29 に終了）。21:43:32 にトレイが新しいプロセスに替わった（親は古いトレイ、コマンドライン `--replaces-running --autostart`、`otak-kvm.exe` は 1 つ、1 分後も同じプロセス）。Restart Manager のイベント 10010 はこのときも出た。設定画面を開いたままの入れ替えと、「バージョン情報」の表示は未確認 |

## 6. 実機確認手順（エージェントは未実施）

1. 2 台目の PC で MWB（または otak-kvm）を起動しておく。
2. このマシンで `dotnet run --project src/OtakKvm.Service` を実行する（ユーザーセッションで実行。サービス＝セッション 0 では `SendInput` が効かない）。
3. 画面端を越えて相手側へ移動し、キー入力が相手に届くことを確認する。
4. 相手画面の反対側の端へ押し付けて、このマシンへ戻ることを確認する。
5. 相手側に居る状態で LAN ケーブルを抜き、数秒以内にこのマシンへ操作が戻ることを確認する。
6. ケーブルを戻し、再接続のログ（[LOGGING.md](LOGGING.md)）が出て、再び端越えできることを確認する。
7. 相手側に居る間はこのマシンのカーソルが消え、手順 4・5 のどちらで戻ってもカーソルが表示されることを確認する（`HideCursorWhenRemote` 既定 true）。
8. （#11）相手の MWB を 10 回再起動（または切断・再接続）し、App の配置画面で相手のスロットが 1 つのままであることを確認する。既存の幽霊スロットは、更新後 7 日たってから最初の接続で消え、4005 が出る。それまでの間も、幽霊の方向へ端を押すと先の生きた相手へ進むか、3002 Reason NoLiveNeighbour（Debug）が出ることを確認する。
9. （#48）App の一般ページで「Ctrl を押している間だけ切り替える」を選び、Ctrl を押さずに端へ押し付けても移らず、Ctrl を押しながらなら移ることを確認する。サービスを再起動しても選んだモードのままで、「常に切り替える」で Ctrl+Alt+E を押すと「切り替えない」に変わり、Ctrl のときは変わらないことを確認する。
10. （#50）この修正を含む版を入れ、トレイを一度手で起動し直す。もっと新しい版（版番号が同じでもコミットが違えばよい）の MSI を上書きで入れ、インストールが終わってから 1 分以内に、トレイの `otak-kvm.exe` が新しいプロセスに替わること（開始時刻がインストールの後、コマンドラインに `--replaces-running`）と、App の「バージョン情報」が新しい版を示すことを確認する。設定画面を開いたまま入れた場合は、新しい版が設定画面を開く。（2026-10-13: 設定画面を閉じた状態での入れ替えだけを確認。§5 の表）

## 7. 残存リスク（未対応・未検証）

| 項目 | 内容 | 状態 |
|---|---|---|
| ブロードキャスト入力 | ローカルで捕捉した入力は入力の持ち主宛てになり、`Target = None` は ALL PC モードだけ（#25、`CapturedInputGate`）。自動テストのみで、3 台以上の実機では未確認 | 対応済み（実機未検証） |
| MWB 1 台に 2 セッション（#46） | 受信と送信の 2 本は同じ ID になり、2 本目は待機（1008）。入力は 1 回だけ届き、primary が落ちると待機が引き継ぐ（1009）。自動テストのみで、PowerToys の実機では未確認。TLA+ モデルは待機と昇格を含まない | 対応済み（実機未検証・未モデル化） |
| ID の変わる相手 | #46 より前の版が保存した MWB の相手の ID（ハンドシェイクごとのランダムな値）は matrix.json に残る。同名の規則（C_MAT_3）で正しい ID がスロットを引き継ぎ、古い名前なしの ID は 7 日で消える（C_MAT_14） | 既存の仕組みで回収 |
| Legacy への `MachineFocusEvent` | MWB の線上形式に対応が無く、Legacy 相手には入口座標が伝わらない | 未対応 |
| IPC `switchActiveMachine` | `MachineSwitcher` 経由で入力を移す（#13、`IpcSwitchHandler`）。生きたセッションの無い相手は false、起動中・捕捉オフ・不正な要求はエラー。パイプに接続できる INTERACTIVE ユーザー（RDP を含む）は誰でも呼べる。自動テストのみで実機未確認 | 対応済み（実機未検証） |
| セッション 0 の `SendInput` | サービスとして動かすと注入が効かない（ユーザーセッション実行が必要） | 設計上の制約 |
| `PairingFlowTests.PairAsync_ValidPin_BothSidesPersistFingerprint` | 並列負荷下で `QuicException` により 1 回失敗。単独実行では成功。HEAD 基準でも再現したため今回の変更とは無関係だが、原因は未調査 | 未調査 |
| `PairingFlowTests.PairAsync_WrongPin_IsRejectedWithReason` | 2026-10-08 の最終検証の全体実行で `QuicException: Connection aborted by peer` により 1 回失敗。単独で 3 回再実行し 3 回とも成功。CLAUDE.md では既知の不安定テストとして扱われているが、原因の裏付けは無い | 未調査 |
| テストの一時ファイル | `PairingFlowTests` は `%TEMP%\pair-server-*.json` / `pair-client-*.json` を削除しない（1 日の実行で 64 個。2026-10-08 に削除済み） | 未対応 |
| Debug ログ量 | 既定で diag sink は Debug。長時間運用時の量は未測定（ローテーション 20 MB × 7） | 未測定 |
| G3 置き換え中の `HasPeer` | #46 で `ReplacePeer` を使うようにし、ブリッジの置き換えと昇格では ID が未登録になる瞬間は無い | 対応済み（未モデル化） |
| マトリクス保存中の端越え | リモート端の判定は `_switchGate` 内でマトリクスを読む。`MatrixStore.Current` はファイル書き込み中と同じロックを取るため、ピア接続や App の保存でマトリクスを書いている間、端越えがファイル書き込み 1 回分待たされうる。#12 以降の書き込みはディスクへのフラッシュ（`Flush(true)`）を含むので、待ち時間は以前より長くなりうる | 未測定 |
| `saveMatrix` の大きさ | 幅・高さに上限が無い。極端に大きな配置を送ると、空きマスの探索（`FindCell`）とファイルが大きくなる。呼べるのはパイプに接続できる INTERACTIVE ユーザーだけ | 未対応 |
| matrix.json の `.bak` | 読めないファイルの写しは時刻付きで残し、自動では消さない。壊れたファイルが繰り返し見つかると増える（1 個は数 KB） | 未対応 |
| 更新後に Service が起動しない（#50） | トレイの入れ替えは Service への新しい接続がきっかけ。更新後に Service が動かなければ、トレイは古い版のまま Service 停止を表示する。Service が（5 秒後の自動再起動などで）動き出せば入れ替わる | 設計上の前提 |
| Restart Manager がトレイを閉じる場合（#50） | 管理者の `msiexec /qb` では閉じなかった（イベント 10010）。別の入れ方で Restart Manager がトレイを閉じ、利用者が違うため起動し直せない場合、トレイは次のサインイン（Run キー）まで起動しない | 未検証 |
| v0.1.9 以前からの更新（#50） | 古いトレイには入れ替えの仕組みが無い。v0.1.10 以降に入れた後、一度だけ手で起動し直す | 設計上の制約 |
| App と Service の版の食い違い | `saveMatrix` の返り値は #12 で bool から結果レコードに変わった。同じ MSI で配るため通常は一致するが、古い App と新しい Service を組み合わせると App は保存結果を読めない | 設計上の前提（同梱） |
| #11 同名の別 PC | 配置は ID が変わった相手を名前で見分ける（#46 より前は MWB の相手の ID が接続ごとに変わっていた）。同じ名前の PC が 2 台あると、片方が切断中のときにもう片方がそのスロットへ移り、2 台の位置が入れ替わることがある。生きているスロットは奪わない | 設計上の制約 |
| #11 名前なしのマシンの削除 | 名前の無いマシンは 7 日接続しないとスロットを失う（名前を送らない相手を含む）。削除は接続時の配置でだけ走り、起動時や定期的には走らない。App で 7 日経過前の配置を保存すると、その時点の幽霊が戻り、そこから 7 日数え直す | 仕様（7 日は定数） |
| #11 待ちの状態 | 同名のスロットが空くのを待つ状態はメモリだけに持つ。Service を再起動すると忘れ、その相手は置かれた空きマスに残る | 未対応（影響は配置の位置だけ） |
| #11 端の移動の変化 | 端は空きマスと切断中のマシンを飛ばすようになった。間を空けて並べた配置では、以前は止まっていた端が先のマシンへ進む。切断中の名前付きマシンに向けた端の拒否は Information の NoLiveSession から Debug の NoLiveNeighbour に変わった | 仕様変更（実機未確認） |
| 切断ハンドラーの例外 | `BridgeService` はハンドラーの例外をログ（`PeerDetachedHandlerFailed`）に記録して握りつぶす。`ReturnLocalIfUnreachable` が例外を投げた場合、所有権は死んだ ID に残る（モデルは例外を仮定していない） | 未検証（ログで検出可能） |
