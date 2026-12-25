# 간이 DHCP 서버 고지

한국어(이 문서) · English: [NOTICE.en.md](NOTICE.en.md)

제작·유지보수: © 2026 Nerdvana Inc. (㈜너드바나), https://nerdvana.co.kr

## 보증 없음

이 소프트웨어는 있는 그대로 제공되며 어떤 보증도 하지 않습니다. 사용으로 생긴 손해에 대해 저작권자는 책임지지 않습니다.

## 네트워크와 사용자 책임

이 프로그램은 DHCP 서버로 동작하며 PC의 IP 설정, Windows 방화벽 규칙, Windows 시간 서비스를 잠시 바꿉니다. 장비에는 포트 확인과 ARP 요청을 보냅니다. 이미 DHCP 서버가 있는 망에서는 쓰지 말고, 직접 관리하거나 허락받은 네트워크에서만 사용하십시오. 판단과 책임은 사용자에게 있습니다.

## 데이터

- 별명, 장비 기록(MAC, IP, 호스트 이름, 시각), 예약, 설정은 아래 폴더의 `data.json`에만 저장합니다. 오류 기록 `crash.log`도 같은 폴더에 있습니다.
  - Windows: `%APPDATA%\SimpleDhcp`
  - Linux: `~/.config/SimpleDhcp`
- PC 설정을 되돌리기 위한 복원 파일은 `%ProgramData%\SimpleDhcp`(Windows), `/var/lib/simple-dhcp`(Linux)에 둡니다. 어댑터 식별자와 추가한 주소가 들어 있습니다.
- 위 파일과 저장한 CSV에는 내 장비 정보가 들어 있으므로 다른 사람에게 보낼 때 유의하십시오.
- 텔레메트리, 자동 업데이트 확인, 오류 보고가 없습니다. 회사 홈페이지 링크는 누를 때만 열립니다.

## 제조사 이름과 상표

제조사 이름은 IEEE가 공개한 MAC 주소 등록부에서 가져왔고, 장치를 설명하는 용도로만 표시합니다. 이 소프트웨어는 IEEE나 표시되는 회사들과 제휴, 후원, 보증 관계가 없습니다. 모든 이름과 상표는 각 소유자의 것입니다.

## 서드파티 구성 요소

이 프로그램은 [MIT 라이선스](LICENSE)로 배포합니다. 배포 파일에 들어 있는 구성 요소와 라이선스는 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)에 있습니다.
