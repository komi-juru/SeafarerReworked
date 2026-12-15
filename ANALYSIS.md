# Seafarer Crest 분석 + 개선 모드 준비 노트

작성 기준: 설치된 게임 빌드(`/Silksong_Data/Managed/Assembly-CSharp.dll` 역컴파일 +
Addressables 번들 `herocontrollerconfigs.bundle`, `crestitems.bundle` typetree 추출, 2026-12-14).
이 문서는 "개선 모드"를 구현하기 전에 필요한 구조 파악과, 실제로 동작하게 만든 스켈레톤
(`SeafarerReworked` BepInEx 플러그인)의 후킹 지점을 기록한 것이다.

## 1. 한눈에 보는 결론

- **Seafarer V1 / V2는 별개 크레스트 에셋이지만 `HeroControllerConfig`(공격 수치 에셋)를 공유한다.**
  즉 평타 속도·대시 스탭·다운스파이크 수치는 V1=V2 동일하고, 버전 차이는 ①슬롯 배치(미세),
  ②로컬라이즈 이름/설명, ③**V2 전용 "핀(Pip)" 자원 시스템**뿐이다.
- Seafarer 공격은 **전 크레스트 중 가장 느리고 무거운 편**이다(공격 지속 0.40s, 쿨다운 0.45s, 회복 0.30s).
  대신 대시 스탭 2연타, 차지 슬래시 체인 3회, 그리고 평타에 **Hook(갈고리 끌기)/Tear(핀 소모 회피성 베기)** 분기가 있다.
- 수치(스칼라)는 전부 `HeroControllerConfig` ScriptableObject 에셋에 있고, 런타임에
  `HeroController.Config`를 통해 읽힌다. **에셋을 건드리지 않고 Harmony getter 패치로 배율만 줄 수 있다** (스켈레톤에서 구현됨).
- 평타 Hook/Tear 분기와 차지 공격(`SF Antic → SF Attack`)의 실제 판정은 C#이 아니라
  **PlayMaker FSM**에 있다. `crest_attacks`·Nail Arts 템플릿을 정적으로 디코드해 확인했다.

## 2. 크레스트 에셋 구조 (ToolCrest)

출처: `dataassets/.../tools/crestitems.bundle` (UnityPy typetree)

| 항목 | Seafarer (V1) | Seafarer_v2 (V2) |
|---|---|---|
| `previousVersion` | 없음 (베이스) | V1 참조 → V2 해금 시 V1 슬롯 장착분 승계, 장착 중이면 자동 전환 (`ToolCrest.Unlock`) |
| `heroConfig` | PathID `2525451035367610574` | **동일 PathID (공유)** |
| 표시 이름/설명 키 | `Bay` 시트 `CREST_SEAFARER_NAME/DESC` | `Bay` 시트 `CREST_SEAFARER_V2_NAME/DESC` |
| 슬롯 | 7개: Skill×1, Red×2, Blue×2, Yellow×2 (잠긴 슬롯 2,3,4번) | 7개 동일 구성, 배치 좌표만 미세하게 넓음 |
| 커스텀 액션 | 없음 | 없음 (Toolmaster와 다름) |

`ToolItemType` enum: `0=Red, 1=Blue, 2=Yellow, 3=Skill`. Seafarer의 Red 슬롯 2개뿐인 구성은
실전 툴 자유도가 낮은 축에 속한다(빨간 툴을 2개), 단 슬롯 자체를 늘리는 패치는 세이브 데이터와
엉키므로 위험도가 높다(§8 후보 참고).

## 3. Seafarer HeroControllerConfig 수치 (V1=V2 공유)

출처: `herocontrollerconfigs.bundle`의 `Seafarer` 에셋. 비교 열은 같은 번들의 다른 크레스트.

| 필드 | Default | Wanderer | Reaper | Warrior | Witch(Whip) | **Seafarer** | Toolmaster | Shaman |
|---|---|---|---|---|---|---|---|---|
| attackDuration | 0.35 | 0.25 | 0.35 | 0.30 | 0.40 | **0.40** | 0.35 | 0.35 |
| attackCooldownTime | 0.41 | 0.30 | 0.50 | 0.39 | 0.45 | **0.45** | 0.45 | 0.50 |
| attackRecoveryTime | 0.15 | 0.10 | 0.30 | 0.20 | 0.30 | **0.30** | 0.20 | 0.10 |
| quickAttackCooldownTime | 0.205 | 0.15 | 0.25 | 0.195 | 0.2375 | **0.2375** | 0.225 | 0.25 |
| quickAttackSpeedMult | 1.5 | 1.5 | 1.5 | 1.5 | 1.5 | **1.5** | 1.5 | 1.5 |
| dashStabSteps / Time | 1 / 0.12 | 1 / 0.20 | 1 / 0.20 | 1 / 0.20 | 2 / 0.15 | **2 / 0.15** | 1 / 0.25 | 1 / 0.18 |
| dashStabSpeed | -50 | -30 | -30 | -35 | -30 | **-30** | -50 | -50 |
| chargeSlashChain | 0 | 0 | 0 | 0 | 3 | **3** | 0 | 0 |
| chargeSlashLungeSpeed | 0 | 0 | 0 | 0 | 0 | **0** | -40 | 0 |
| downSlashType / Event | 0 / (없음) | 1 / (없음) | 2 / RPR DOWNSLASH | 2 / WARRIOR DOWNSLASH | 2 / WITCH DOWNSLASH | **2 / SF DOWNSTAB** | 2 / TOOLMASTER DOWNSLASH | 2 / SHAMAN DOWNSLASH |
| downspikeSpeed / Time | 26 / 0.10 | 15 / 0.16 | 13 / 0.15 | 20 / 0.08 | 5 / 0.16 | **5 / 0.16** | 5 / 0.16 | 26 / 0.10 |
| canTurnWhileSlashing | 0 | 0 | 0 | 0 | 0 | **0** | 0 | 1 |
| wallSlashSlowdown | 1 | 0 | 1 | 1 | 0 | **0** | 1 | 1 |

핵심 관찰:

- Seafarer 수치는 Witch(`Whip` 에셋)와 **수치상 완전히 동일**하다. 차이는
  `downSlashEvent`(`SF DOWNSTAB` vs `WITCH DOWNSLASH`)와 전용 애니메이션 라이브러리뿐.
  → 템포 패치를 "이 에셋 참조 동일성"으로 한정하면 Witch를 건드리지 않는다(스켈레톤 구현 방식).
- `HeroController`는 공격마다 `Config.AttackDuration` 등을 읽는다(Attack 실행 시
  `attackDuration = Config.AttackDuration`, 퀵어택 시 `*= 1/QuickAttackSpeedMult`).
- 차지 공격 런지 속도(`chargeSlashLungeSpeed`)는 0 — 전진 이동은 FSM(`SF Attack`의
  `SetVelocityByScale` + `DecelerateXY`)이 담당한다. 기존 FlintTweaks에서도 Seafarer 차지
  찌르기의 무기 오프셋을 5.2로 따로 취급한 바 있다.

## 4. 평타 구성: Slash / Hook / Tear 3분기

Seafarer 전용 애니메이션 라이브러리(41클립) 이름에서 구조가 드러난다:

- 일반: `Slash`, `SlashAlt`, `UpSlash` (+각 Effect)
- **Hook**: `Slash Hook`, `SlashAlt Hook`, `UpSlash Hook`, `Downstab Hook`, `Dash Attack Hook`, `Hook Cancel`
  (12fps) — 명중 시 갈고리로 적/지형을 끌어당기거나 따라가는 갈고리 대시 계열
- **Tear**: `Slash Tear`, `SlashAlt Tear Antic`, `UpSlash Tear`, `Downstab Tear`, `Dash Attack Tear` (+Effect들)
- 기타: `Wall Slash`(벽 슬래시, slowdown 없음), `Dash Attack Antic/Leap/Slash`, `Needle Art Antic/Attack`,
  `BindCharge/BindBurst ... Alt`

즉 평타 버튼이 상황에 따라 일반 베기 / 훅 / 티어로 갈리는 구조인데, **분기 판정 자체는
HeroController C#가 아니라 히어로 공격 FSM(PlayMaker)**에 있다. C#에 있는 Seafarer 전용
메서드는 아래뿐이다 (§5, §6). 분기 조건은 `crest_attacks` 템플릿을 정적으로 디코드해 파악했다 (§7).

## 5. 차지 공격 (Nail Arts FSM 템플릿)

출처: 기존 조사 산출물 `obj/witch-investigation/nailarts_template_full.json` (Nail Arts 템플릿)

- 이벤트 `SEAFARER` → 상태 `SF Antic` → (`FINISHED`) → `SF Attack` → (`FINISHED`) → `Set Finished`
- `SF Antic`: `SetGameObject(Current Charge Slash = Charge Slash Seafarer)`,
  `Tk2dPlayAnimationWithEvents("Needle Art Antic")`, `DecelerateV2`, `SendMessageV2(flashFocusHeal)`,
  `ActivateGameObject(Sphere Flash)`
- `SF Attack`: `CallMethodProper(HeroController.ClearSaltHit)`,
  `Tk2dPlayAnimationWithEvents("Needle Art Attack")`, `ActivateGameObject(Current Charge Slash)`,
  `SetVelocityByScale`, `DecelerateXY`

주의: 차지 공격 속도는 이 FSM 액션 파라미터(byteData에 패킹된 float들)에 박혀 있어서
HeroConfig 배율만으로는 템포가 안 움직인다. 바꾸려면 런타임 FSM 액션 인스턴스를 패치하거나
FSM 템플릿을 교체해야 한다(위험도 중간~높음, §8).

## 6. V2 전용 핍(Pip) 시스템 — C# 라이프사이클 전부 확인됨

타입: `HeroController.SeafarerV2CrestStateInfo { int PipsLeft }`, 프로퍼티 `SeafarerV2State`.
HUD: `BindOrbHudFrame.SeafarerV2CrestRoutine`이 핍 애니메이터들로 표시(최대 3개 전제).

| 사건 | 코드 | 동작 |
|---|---|---|
| 핍 획득 | `BindCompleted()` (Bind 완료 시) | V2 장착 중이면 `PipsLeft = min(PipsLeft+1, 3)` |
| 핍 소모 | `SeafarerTearConsumePip()` → bool | `PipsLeft<=0`이면 false(티어 불가), 아니면 -1 후 true. 공격 FSM이 호출하는 것으로 보임 |
| 티어 무적 | `SeafarerTearInvuln()` | `parryInvulnTimer = INVUL_TIME_SEAFARER_TEAR` (히어로 프리팹에 직렬화된 public 필드) |
| 피격 리셋 | `OnHeroTookDamage()` → `ResetSeafarerV2CrestState()` | **데미지를 받으면 핍 전량(0개) 초기화** |
| 크레스트 교체/리셋 | `ResetAllCrestState()` | 동일하게 0으로 초기화 |

즉 V2의 게임플레이 루프는 "Bind로 핍을 채우고 → 티어로 소모하며 무적 베기 → 맞으면 전부 날아감"이다.
개선 포인트가 가장 또렷한 곳이기도 하다(§8-1, §8-2).

미확인: `INVUL_TIME_SEAFARER_TEAR` 실측값은 정적 추출에 실패했다(히어로 프리팹 번들을 찾지 못함).
스켈레톤은 티어 첫 발동 시와 크레스트 교체 시 로그에 찍어주므로, 게임에서 한 번 켜면 실측된다.

## 7. 갈고리(Hook) 메커니즘

평타 공격 FSM은 Nail Arts가 아니라 `crest_attacks` 템플릿(fsmtemplates 번들, 126개 상태)이다.
Seafarer 훅 획득 흐름:

1. 평타 명중 시 `DamageEnemies`가 대상을 기록하고, `GetLastHookTarget()`이
   **그 베기에 맞은 대상 중 가장 가까운 것**(`HealthManager.GetHookTarget()`)을 반환한다.
   → 탐지 거리 상수는 없고, 훅 범위는 곧 평타 히트박스 도달거리다.
2. `SF Hook Forwards`/`SF Hook Up`/`SF Hook Down` 상태에서 타겟까지의 X/Y 거리를 재고
   `BoxColliderSweep`으로 장애물 여부를 확인한 뒤, `CheckSeafarerHookCondition`으로
   타겟의 `SeafarerHookCondition.IsAllowed`를 판정한다 (`HookAllowed`/`HookPrevented`).
3. 허용되면 `Hooked` 상태: `SeafarerHookFollow`가 매 FixedUpdate Hornet 속도를
   타겟 속도(`HookByTransform` 시뮬레이션 velocity 또는 Rigidbody2D velocity)에 복사하고,
   입력에 따라 `Tear Antic`/`Drop`/`Jump Recoil?`/`Hook To Dash`/`Hook To Harpoon` 등으로 갈린다.
   `wallScramble`이면 Y속도 20 고정(`Scramble` 상태).

config 노브는 두 개만 남겼다:

- **첫타 도달거리** (`Hook/ReachMultiplier`, 1번 획득): 바닐라에서 "멀리서 때려도
  일정거리 안이면 첫타에서 적한테 텔포해서 맞추는" 그 일정거리는 FSM 상수가 아니라
  **평타 폴리곤 히트박스 자체의 도달거리**다. 히어로 프리팹(`heroloading_assets_all.bundle`)의
  `Attacks/Seafarer/Slash` PolygonCollider2D는 로컬 x −4.65..+0.33 (scale 0.83) ≈
  전방 3.9 월드 유닛에 닿고, AltSlash/WallSlash/UpSlash/Dash Stab도 비슷한 축 방향 도달거리,
  Downstab은 로컬 y −3.50까지 닿는다. 이 안에서 첫타가 맞으면 `Hook Start`의
  Translate/러시로 바로 붙는다.
  따라서 거리 조절은 이 폴리곤 꼭짓점을 공격축(X, Downstab은 Y)으로만 배율 스케일하는
  방식으로 구현한다 (`SeafarerSlashReachPatch`, 크레스트 교체 시 적용, 원본 스냅샷 유지).
  FSM 판정·텔포·팔로우는 전혀 건드리지 않으며, Tear 데미저는 범위 밖이라 제외.
  (한때 베기 빗나가도 최근접 적을 합성해 넘기는 방식을 넣었으나, 바닐라 흐름을 거스려서 제거함.)

위/아래 평타의 훅 미작동 원인도 확인됨:

- 전방 계열(Slash/AltSlash/WallSlash/Dash Stab) 슬래시 GO에는 `seafarer_slash_hook` FSM이 붙어 있어
  첫타(DEALT NONLETHAL DAMAGE) 때 `SF HOOK` 계열 이벤트를 crest_attacks로 보낸다.
  그런데 **UpSlash와 Downstab 평타 GO에는 이 FSM이 없다.** 그래서 `SF HOOK UP`은
  Idle→SF Hook Up 전이가 살아있는데도 아무도 보내지 않고,
  `SF Hook Down` 상태는 들어오는 전이 자체가 없는 고아 상태다
  (SF Downstab의 ATTACK LANDED는 Prevent Recoil로 간다).
- 수정 (`SeafarerUpDownHookPatch`, config 없음): UpSlash/Downstab 평타 데미저가 실제로
  데미지를 줬을 때 C#에서 `SF HOOK UP`/`SF HOOK DOWN`을 보내고,
  아래쪽은 빠진 전이 `SF Downstab --SF HOOK DOWN--> SF Hook Down` 하나만 런타임에 잇는다.
  이후 스윕·HookCondition·Hook Start·Hooked 팔로우는 전부 기존 상태가 그대로 수행한다.
  (참고: 위/아래 훅은 개발진이 넣으려다 만 흔적이 역력하다 — UpSlash Hook/UpSlash Tear,
  Downstab Hook/Downstab Tear 클립과 SF Hook Up/Down 상태, Stopper U/V/D 참조는 다 있는데
  정작 트리거 FSM·Stopper 오브젝트·전용 Tear Antic 클립·진입 전이가 빠져 있다.
  윗공격 찢기가 아래로 나가는 것도 SF Hook Up에 박힌 `Tear Velocity Y=-35` 설계 그대로다.)

- `HeroController.SeafarerJumpRecoilLeft/Right()` → `Recoil(RECOIL_HOR_VELOCITY)`,
  `SeafarerToolKickoff()` → `startWithRecoilBackLong = true` (도구 킥오프 시 긴 반동).

## 8. 개선 후보 (방향 선택지) + 후킹 지점

스켈레톤에 이미 넣어둔 것(기본값 전부 바닐라 수치라 무해)과, 아직 구현하지 않은 후보를 나눠 적는다.

### 스켈레톤 구현 완료 (설정으로 켜면 동작)

| # | 개선 | 후킹 지점 | 설정 키 (기본값=바닐라) |
|---|---|---|---|
| 1 | 훅 첫타 도달거리 | `HeroController.SetConfigGroup` postfix에서 Seafarer 평타 폴리곤 꼭짓점을 공격축으로 배율 스케일 (원본 스냅샷→멱등 적용) | `Hook/ReachMultiplier` (1.0=바닐라 약 3.9유닛) |
| 1b | 치명타에도 달라붙기 | 윗공격: 치명타 검사 우회. 전방: damager FSM의 Send Lethal Event 이벤트명을 Hook Event로 교체 (끄면 원복). 붙어 있는 동안 적의 Die()는 지연해 붙기 종료 후 죽는 모션을 재생 | `Hook/AttachOnLethal` (true=기본 켜짐, false=바닐라) |
| 1c | 붙는 시간 | Hooked 상태의 FloatCompare(Hooked Timer vs 상수) 임계값을 설정값으로 교체 + 올린 만큼 Hooked(0.4)/Tear Antic(0.5) 적 쿨다운도 같은 delta로 연장 | `Hook/AttachTimeSeconds` (0.35=바닐라 .. 0.5) |
| 2 | 위쪽 평타 훅 트리거 + 찢기 연계 | `DamageEnemies.DoDamage(GameObject,bool)` postfix: Seafarer UpSlash 첫타(비치명) 시 `SF HOOK UP` 송신 + `Tear Antic Anim` 변수에 기존 클립(`Slash Tear Antic`) 지정. 아래쪽 평타는 건드리지 않음 — 바닐라 SF Downstab 포고/다운스파이크 동작 유지 (사용자 요청으로 훅 시도 철회) | (config 없음, 상시 동작) |
| 3 | Hooked 진입 완성 (스포퍼 생성) | 프리팹에 없는 SF Hook Stopper U/V/D를 런타임 생성(앵커 2개 + 센터 박스 트리거 V)해 바닐라 SF Hook Up 위치잡기와 Hook To Enemy V의 Trigger2dEvent가 그대로 HOOK→Hooked 전이를 타게 함. V의 CheckTrackTriggerCountV2는 진입 즉시 종료를 유발해 비활성화. 러시 속도는 FixedUpdate에서 rigidbody로 적용(거리 비례, 바닐라 범위 내에서는 20). 붙은 뒤 보호는 바닐라 Hooked/Tear Antic의 적 쿨다운(0.4s/0.5s)이 그대로 적용됨. 아래공격 전용 복구/억제 코드는 제거됨 | (config 없음, 상시 동작) |

### 미구현 후보 (원하는 방향을 알려주면 구현)

| 후보 | 방법 | 난이도/주의 |
|---|---|---|
| A. 핍 충전 조건 확장 (처치/실크 소모/도구 사용 시 +1 등) | `BindCompleted` 외 획득 트리거를 패치해 `SeafarerV2State.PipsLeft` 조작. HUD는 `BindOrbHudFrame` 루틴이 매 프레임 폴링하므로 자동 반영 | 낮음~중간. 상한 3(하드코딩 `< 3`)과 HUD 핍 개수는 패치 대상 |
| B. 차지 공격(SF Attack) 속도/거리 | Nail Arts FSM의 `SetVelocityByScale` 액션 인스턴스 패치, 또는 `chargeSlashChain` 배율 | 중간~높음. FSM 액션 파라미터는 byteData 패킹이라 런타임 덤프 선행 필요 |
| C. 대시 스탭 강화 (steps/time 배율) | HeroConfig getter `DashStabSteps/Time` 추가 패치 (3번과 동일 패턴) | 낮음. 이미 같은 패턴이라 복사만 하면 됨 |
| D. 다운스탭/업슬래시 커스텀 | `SF DOWNSTAB` 이벤트 수신 FSM 상태 조사 후 패치 | 높음. FSM 덤프 분석 선행 |
| E. 슬롯 구성 변경 (빨강 슬롯 등) | `ToolCrest.Slots` 배열 런타임 변형 또는 세이브 슬롯 데이터 조작 | 높음/위험. UI 네비게이션 인덱스·세이브 호환성 깨지기 쉬움 |
| F. 핍 HUD를 늘리기 (최대 핍 확장) | `BindCompleted`의 `< 3` 패치 + `BindOrbHudFrame.seafarerV2PipAnimators` (비공개 필드) 조작 | 중간. 핍 애니메이터가 3개 이하로 직렬화돼 있으면 표시만 부족해짐 |

## 9. 빌드 / 테스트 방법

```powershell
dotnet build SeafarerReworked\SeafarerReworked.csproj -c Release
```

- 기존 FlintTweaks와 같은 방식: 빌드 시 게임 플러그인 폴더(`BepInEx/plugins/Seafarer Reworked/`)에
  DLL+PDB 복사, `SeafarerReworked/release/Seafarer Reworked-0.1.0.zip` 패키징.
  (플러그인 폴더·zip 이름은 AssemblyTitle 기준이라 공백 포함. DLL 파일명은 `SeafarerReworked.dll`)
- 설정 파일: `BepInEx/config/silksong.seafarerreworked.cfg` (첫 실행 시 생성, 기본값 전부 바닐라).
- 티어를 처음 한 번 쓰면 `LogOutput.log`에 `[Seafarer Reworked] INVUL_TIME_SEAFARER_TEAR` 실측값이 찍힌다.
- 설정은 세 가지다: `Hook/ReachMultiplier` (갈고리 거리), `Hook/AttachOnLethal`, `Hook/AttachTimeSeconds` (붙는 시간).
- FlintTweaks와 동시 설치 가능(별개 플러그인 ID `silksong.seafarerreworked`).
  단 FlintTweaks 쪽에도 "Charge Slash Seafarer" FX 오프셋(5.2) 처리가 있으므로,
  차지 FX를 건드리는 패치를 나중에 넣을 땐 상호작용을 확인할 것.

## 10. 출처/추출물 위치

- C# 역컴파일: `obj/seafarer-analysis/decomp/` (HeroController, HeroControllerConfig, ToolCrest,
  GlobalSettings.Gameplay, BindOrbHudFrame, PlayMaker 액션들)
- 에셋 수치 원본(JSON): `obj/seafarer-analysis/hero_configs_all.json`, `crestitems.json`
- 재추출 스크립트: `obj/seafarer-analysis/scan_seafarer.py` (UnityPy, `obj/witch-investigation/pydeps` 사용)
- Nail Arts FSM 템플릿: `obj/witch-investigation/nailarts_template_full.json` (기존 조사 재사용)
- 평타 FSM 템플릿: `obj/seafarer-analysis/crest_attacks_template_full.json` (`fsmtemplates_assets_shared.bundle`의 `crest_attacks`, 재추출: `obj/seafarer-analysis/decode_hook_state.py`)

## 11. 미확인 사항 (TODO)

1. `INVUL_TIME_SEAFARER_TEAR` 실측값 — 진단 로그로 확인 예정.
2. 크레스트 설명문 원문(`Bay` 시트 `CREST_SEAFARER(_V2)_DESC`) — 로컬라이즈 번들에 압축돼 있어
   정적 추출 실패. 게임 내 툴 설명 화면 캡처로 대체 가능.
3. 평타 Hook 획득 흐름은 `crest_attacks` 템플릿에서 확인됨(§7). 남은 건 Tear 진입 조건
   (`Tear Antic`으로 가는 핍/입력 판정)과 상태별 세부 파라미터.
4. `SF Attack`의 `SetVelocityByScale` 수치 — 템플릿 byteData 디코드 또는 런타임 덤프 필요.
