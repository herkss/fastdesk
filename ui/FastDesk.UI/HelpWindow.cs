using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FastDesk.UI;

/// <summary>Help → View Help (F1): a short user guide and the keyboard shortcuts, in the UI language.</summary>
public sealed class HelpWindow : Window
{
    private static HelpWindow? _open;

    public static void ShowFor(Window owner)
    {
        if (_open is { IsLoaded: true })
        {
            _open.Activate();
            return;
        }
        _open = new HelpWindow { Owner = owner };
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    private sealed record Section(string Title, string[] Items);

    private sealed record Guide(string Title, Section[] Sections, string ShortcutsTitle, (string Keys, string What)[] Shortcuts, string Footer);

    private HelpWindow()
    {
        var g = GuideFor(L.Code);
        Title = g.Title;
        Width = 760;
        Height = 680;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        SourceInitialized += (_, _) => Services.WindowStyling.Apply(this);

        var page = new StackPanel { Margin = new Thickness(32, 24, 32, 28), MaxWidth = 760 };
        page.Children.Add(new TextBlock { Text = "FastDesk", FontSize = 26, FontWeight = FontWeights.SemiBold });
        var sub = new TextBlock { Text = g.Title, FontSize = 14, Margin = new Thickness(0, 0, 0, 8) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        page.Children.Add(sub);

        foreach (var s in g.Sections)
        {
            page.Children.Add(Heading(s.Title));
            var card = Card();
            var list = new StackPanel();
            foreach (var item in s.Items)
            {
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var dot = new TextBlock { Text = "•", Width = 16, FontWeight = FontWeights.Bold };
                dot.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                DockPanel.SetDock(dot, Dock.Left);
                row.Children.Add(dot);
                row.Children.Add(new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap, LineHeight = 20 });
                list.Children.Add(row);
            }
            card.Child = list;
            page.Children.Add(card);
        }

        page.Children.Add(Heading(g.ShortcutsTitle));
        var keys = new Grid();
        keys.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        keys.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < g.Shortcuts.Length; i++)
        {
            keys.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var (k, what) = g.Shortcuts[i];
            var chip = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(0, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Left };
            chip.SetResourceReference(Border.BackgroundProperty, "HoverFill");
            chip.Child = new TextBlock { Text = k, FontFamily = new FontFamily("Consolas, Segoe UI"), FontSize = 12 };
            var desc = new TextBlock { Text = what, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(chip, i);
            Grid.SetRow(desc, i);
            Grid.SetColumn(desc, 1);
            keys.Children.Add(chip);
            keys.Children.Add(desc);
        }
        var keyCard = Card();
        keyCard.Child = keys;
        page.Children.Add(keyCard);

        var footer = new TextBlock { Text = g.Footer, FontSize = 12, Margin = new Thickness(0, 18, 0, 0), TextWrapping = TextWrapping.Wrap };
        footer.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        page.Children.Add(footer);

        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
    }

    private static TextBlock Heading(string text) =>
        new() { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) };

    private static Border Card()
    {
        var b = new Border { Padding = new Thickness(16, 10, 16, 10), BorderThickness = new Thickness(1) };
        b.SetResourceReference(Border.BackgroundProperty, "Surface");
        b.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        b.SetResourceReference(Border.CornerRadiusProperty, "R.Panel");
        return b;
    }

    // ------------------------------------------------------------------ content

    private static Guide GuideFor(string lang) => lang switch
    {
        "en" => En,
        "ja" => Ja,
        "es" => Es,
        "zh" => Zh,
        _ => Ko,
    };

    private static readonly Guide Ko = new("도움말",
    [
        new("시작하기",
        [
            "왼쪽 폴더 트리에서 작업 공간, 사용자 폴더, 가상 프린터 수신함, 링크 폴더, 태그, 휴지통을 고릅니다.",
            "내 PC: 폴더 트리의 [내 PC]를 펼치면 바탕 화면·내 문서·다운로드·사진과 모든 드라이브가 탐색기처럼 트리로 나옵니다. 폴더를 고르면 그 안의 파일이 목록으로 보이고, 파일을 두 번 클릭하거나 [선택 파일을 데스크로 가져오기]로 작업 공간에 가져옵니다(목록의 폴더를 두 번 클릭하면 그 폴더로 들어갑니다). 폴더 우클릭 → 탐색기에서 열기 / 이 폴더의 문서 모두 가져오기 / 링크 폴더로 추가.",
            "파일 열기: 목록에서 PDF·그림 파일을 두 번 클릭하면 데스크로 가져오지 않고 FastDesk 뷰어로 바로 열어 봅니다(뷰어를 닫으면 사라집니다). 엑셀·텍스트 등 다른 파일은 연결된 프로그램으로 열립니다. [선택 파일을 데스크로 가져오기]를 누르면 쪽지가 왼쪽 작업 공간으로 날아가 가져온 곳을 알려 줍니다.",
            "가운데 데스크에 문서가 카드로 놓입니다. 탐색기에서 PDF·이미지를 끌어다 놓거나 [파일 → 가져오기]로 추가합니다.",
            "카드를 더블클릭(또는 Enter)하면 뷰어가 열립니다. 원본 파일은 절대 바뀌지 않고, 모든 편집은 기록으로만 저장됩니다.",
        ]),
        new("데스크 다루기",
        [
            "Ctrl+휠: 확대/축소 · 휠: 위아래 이동(Shift+휠: 좌우) · 휠 버튼(또는 Space)을 누른 채 드래그: 끈 방향으로 화면 이동 · 휠 버튼 더블클릭: 전체 보기. 데스크는 왼쪽·위쪽이 막혀 있습니다.",
            "빈 곳에서 드래그하면 여러 카드를 한 번에 선택합니다. Ctrl/Shift+클릭으로 선택을 더하거나 뺍니다.",
            "아래 도구 막대의 [격자]/[겹치기]와 정렬 기준(이름·날짜·페이지 수)으로 카드를 자동 정렬합니다.",
        ]),
        new("묶기 · 풀기 · 합치기",
        [
            "카드를 다른 카드 위에 끌어놓거나 여러 개를 선택하고 [묶기]를 누르면 바인더(묶음)가 됩니다.",
            "[풀기]를 누르면 묶음 안의 문서가 대각선으로 살짝 겹쳐 펼쳐집니다.",
            "[합치기]는 하나의 문서로 병합하고, [분할]은 N쪽씩 나눕니다. 페이지마다 용지 크기는 그대로 유지됩니다.",
        ]),
        new("페이지 편집과 주석 (뷰어)",
        [
            "회전, 크롭, 페이지 삽입·교체·삭제·추출, 현재 페이지부터 분할, 페이지 번호를 넣을 수 있습니다. 왼쪽 썸네일을 끌어 순서를 바꿉니다.",
            "아래 도구: 포스트잇, 형광펜, 텍스트, 사각형·원·직선·화살표, 도장(결재·날짜·이미지), 흰색 마스킹.",
            "도장 줄(위쪽 바로 아래): 모든 도장이 미리보기 아이콘으로 나열되어, 누르면 바로 그 도장으로 찍을 수 있습니다. 도장·서명 그림을 복사한 뒤 뷰어에서 Ctrl+V(또는 [붙여넣기])를 누르면 흰 배경을 투명하게 다듬어 새 도장으로 등록됩니다. [추가…]나 그림 파일 끌어 놓기로도 등록하고, 아이콘 우클릭으로 이름 바꾸기·삭제합니다.",
            "영역 복사: 뷰어 아래 도구에서 [영역 복사]를 고르고 페이지를 드래그해 영역을 정한 뒤 Ctrl+C(또는 우클릭 → 선택 영역 복사). 주석·마스킹까지 보이는 그대로 그림으로 복사됩니다. 다른 문서를 뷰어로 열고 Ctrl+V를 누르면 같은 크기로 붙고(끌어서 이동, 우클릭 → 속성에서 크기), 워드·엑셀·메신저 등 다른 프로그램에도 그림으로 붙여넣을 수 있습니다. 다른 곳에서 복사한 그림도 Ctrl+V로 페이지에 붙습니다(어떤 도구를 골랐든 붙여넣기만 됩니다 — 도장 등록은 도장 줄의 [붙여넣기]·[추가…]로). 붙인 그림은 모서리·변의 네모 손잡이를 끌어 크기를 바꿉니다(끄는 방향으로만 늘고 줄며, Ctrl을 누른 채 끌면 가로·세로 비율을 유지한 채 확대·축소).",
            "그리기 보조: 사각형·원·마스킹을 그릴 때 Shift = 정사각형·정원, Ctrl = 누른 곳을 가운데로(둘 다 = 가운데 기준 정사각형·정원). 직선·화살표는 Shift = 0°·45°·90°로 맞춤, Ctrl = 15° 단위. 색은 색 점 옆 [더 많은 색 → 색 편집 ▸]에서 스펙트럼·밝기·RGB로 고르고, 스포이드 단추로 페이지의 색을 집어 씁니다. 도장은 찍은 뒤(선택한 상태에서) 위쪽 도장 줄의 ↺ ↻ 단추로 15°씩(Shift: 90°) 돌리고, 각도 숫자를 누르면 0°로 돌아옵니다. 속성 창의 [회전]으로도 바꿉니다.",
            "회전한 페이지: 회전한 문서에 넣는 글자·도장·포스트잇·붙여넣은 그림은 항상 화면에서 바로 보이는 방향으로 들어가며, 하나씩 선택해 도장 줄의 ↺ ↻ 또는 속성의 [회전]으로 따로 돌릴 수 있습니다. 텍스트는 속성의 [글꼴]에서 PC에 설치된 글꼴을 고릅니다. 붙여넣은 그림은 속성의 [투명도]로 비치게 할 수 있습니다. Ctrl을 누른 채 도장·도형·선·텍스트 등을 끌면 복사본이 놓입니다.",
            "뷰어 인쇄: 뷰어 위쪽 오른쪽의 프린터 단추(또는 Ctrl+P, 페이지 우클릭 → 인쇄…)로 Windows 인쇄 창을 엽니다. 프린터·매수와 함께 모든 페이지 / 현재 페이지 / 선택한 페이지 / 페이지 범위를 고를 수 있고, 주석·마스킹·회전·크롭·페이지 번호가 보이는 그대로 300 dpi로 인쇄됩니다. 페이지는 용지 방향에 맞춰 돌리고, 용지보다 크면 줄여서 가운데에 놓습니다.",
            "앙카·스리브 산출 (aiwa): 도면 PDF 카드를 우클릭 → [도면 산출 (aiwa) → 앙카 산출… / 스리브 산출…], 또는 리본 [홈 → 도면 산출]. aiwa와 같은 산출 엔진이 범례·통심을 찾아 종류별로 세고(스리브는 벽두께별), 그림에 색 동그라미로 표시합니다. 동그라미를 누르면 빼기·종류 변경, 빈 곳을 누르면 추가하며, 고친 모양은 견본으로 이 PC에 저장되어 다음 도면부터 반영됩니다. [표 복사]는 엑셀용, [인쇄], [캔버스에 결과 놓기]는 결과를 A3 PDF 문서로 데스크에 놓습니다. CAD에서 만든 PDF만 읽을 수 있습니다(WebView2 런타임 필요).",
            "뷰어에서는 위쪽 [앙카 산출] [스리브 산출] 버튼이나 페이지 우클릭 → [도면 산출 (aiwa)]로 보고 있는 페이지를 바로 셉니다. [JWW·DXF 대조…]로 같은 도면의 JWW·DXF 파일을 열면 종류별 PDF / CAD 수량과 차이를 표에 보여 주고, 위치가 다른 곳을 검은 큰 동그라미로 표시합니다. 도장 줄의 도장 아이콘을 우클릭하면 수정·그림 바꾸기·삭제·도장 줄 숨기기를 할 수 있고, 숨긴 도장 줄은 아래 도구 줄의 [도장 줄 보이기]로 다시 보입니다.",
            "텍스트 도구: 페이지를 클릭하면 그 자리에 커서가 깜빡이고 바로 입력됩니다. Enter = 적용, Shift+Enter = 줄바꿈, Esc = 취소. 휠을 페이지 끝까지 내리면 다음 페이지로(위로 올리면 이전 페이지로) 넘어가고, Ctrl+휠은 확대/축소입니다.",
            "뷰어 휠: 휠만 돌리면 한 칸에 한 페이지씩 넘어가고, Ctrl을 누른 채 돌리면 확대/축소, Shift+휠은 좌우 이동입니다. 확대한 페이지는 끌어서 옮깁니다.",
            "카드 크기: 캔버스의 카드는 실제 용지 크기에 비례해 보입니다(A4는 A3의 절반). 묶음은 첫 장 크기로 보이고, 풀면 각자의 용지 크기로 돌아갑니다. A3보다 큰 도면은 A3 크기로 보입니다.",
            "바로 세우기: 묶음을 풀거나 분할하면 가로로 누운 내용의 페이지를 자동으로 돌려 바로 보이게 합니다(글자가 있는 PDF는 글자 방향으로, 스캔본은 Windows OCR로 판단). Ctrl+Z로 되돌리고, [설정 → 일반 → 바로 세우기]에서 끌 수 있습니다.",
            "카드 우클릭 → 내용 바로 세우기로 언제든 다시 확인할 수 있습니다. 스캔본은 설치된 모든 Windows OCR 언어(일본어·한국어·영어 등)로 읽어 보므로, 일본어 문서는 Windows에 일본어 OCR(언어 팩)이 있어야 판단됩니다. FastDesk가 꺼져 있을 때 FastDesk 프린터로 인쇄하면 FastDesk가 자동으로 켜지고 인쇄물이 캔버스에 놓입니다.",
            "바로 세우기 확인: 바로 세우기가 끝나면 모든 페이지가 지금 방향대로 작은 그림으로 나옵니다. 자동으로 돌린 페이지는 파란 표시, 방향을 판단하지 못한 페이지(글자가 거의 없는 도면·사진 등)는 주황 테두리로 보이며(페이지 순서는 그대로), 클릭하면 오른쪽으로 90°, 우클릭하면 왼쪽으로 90° 돌아갑니다.",
            "방향 판단 순서: ① PDF 안의 글자 방향 → ② 페이지 모양을 보고 방향을 판단하는 AI 모델(FastDesk에 들어 있어 인터넷·일본어 OCR 없이 동작, 확실할 때만 돌림) → ③ Windows OCR(모델과 답이 같을 때만) → 그래도 애매하면 확인 창에 주황 테두리로 남깁니다.",
            "켜고 끄기: 위쪽 [화면 고정] 옆의 [바로 세우기] 스위치가 켜져 있을 때만 풀기·분할에서 페이지를 바로 세웁니다. 꺼져 있으면 그대로 풀기·분할만 합니다(필요하면 카드 우클릭 → 내용 바로 세우기).",
            "인쇄물: 스위치가 켜져 있으면 외부 프로그램에서 FastDesk로 인쇄한 문서도 캔버스에 놓이기 전에 글자 방향으로 바로 세워져 들어옵니다(글자 정보가 없는 인쇄물은 들어온 직후 AI 모델이 조용히 바로 세웁니다).",
            "주석은 원본 위에 겹쳐지는 층이라 언제든 이동·수정·삭제할 수 있고, Ctrl+Z / Ctrl+Y로 되돌립니다.",
        ]),
        new("인쇄와 FastDesk 프린터",
        [
            "카드를 우클릭 → [인쇄 → FastDesk로 인쇄]를 누르면 주석이 입혀진 PDF 문서가 원본 옆에 놓입니다(묶음은 모든 페이지가 PDF 한 개로).",
            "용지 바꾸기: 카드 우클릭 → [A4 ↔ A3](또는 홈 → 도구 → 용지 바꾸기)를 누르면 A4 문서는 A3로, A3 문서는 A4로 크기를 맞춘 복사본 PDF가 원본 옆에 놓입니다(주석 포함, 가로·세로 방향 유지, Ctrl+Z로 취소). 두 용지는 [설정 → 일반 → 용지 바꾸기]에서 B5 ↔ B4 등으로 바꿀 수 있습니다.",
            "[파일 → FastDesk 프린터 설치…]로 Windows 프린터를 설치하면, 브라우저·엑셀 등 어떤 프로그램에서든 \"FastDesk\"로 인쇄해 지금 보고 있는 데스크로 보낼 수 있습니다. 인쇄할 때마다 따로 한 문서로 들어오고, 여러 페이지면 그 인쇄분만 하나로 묶입니다.",
            "인쇄 창에 \"FastDesk\"가 보이지 않으면 [파일 → 설정… → FastDesk 가상 프린터 → 설치 / 복구]를 누르거나 설치 폴더의 FastDeskPrinter.exe를 더블클릭하세요. 실패하면 이유가 창에 표시됩니다. 설치 뒤에는 열려 있던 인쇄 창을 닫고 다시 여세요.",
            "[인쇄 → 기본 프린터로 인쇄…]는 실제 프린터로 보냅니다.",
        ]),
        new("검색과 OCR",
        [
            "위쪽 검색창(Ctrl+F)에서 파일명·태그·본문을 한 번에 찾습니다.",
            "스캔 문서는 [OCR]을 눌러 글자를 인식하면 본문 검색이 됩니다. Tesseract가 설치되어 있으면 Tesseract를, 없으면 Windows OCR을 씁니다.",
            "OCR 저장소: 왼쪽 폴더 창의 [OCR 저장소]에 OCR로 인식한 문서가 모두 모입니다(PDF에 원래 들어 있던 글자는 제외). 문서를 고르면 인식한 텍스트를 쪽별로 보고, 텍스트 복사 · 텍스트 파일(.txt)로 저장 · 모두 저장 · 문서 열기 · 다시 인식을 할 수 있습니다. 텍스트는 FastDesk 데이터베이스(recipe.db)에 문서와 함께 저장됩니다.",
            "DocuWorks 문서(.xdw/.xbd): 캔버스에 끌어 놓거나 가져오기·내 PC 목록에서 가져오면, PC에 설치된 DocuWorks 또는 무료 DocuWorks Viewer Light가 FastDesk 프린터로 인쇄해 PDF로 캔버스에 놓입니다(FastDesk가 형식을 직접 읽지는 않습니다). DocuWorks의 주석은 페이지에 그대로 새겨집니다.",
        ]),
        new("내보내기와 공유",
        [
            "[PDF]: 표준 PDF로 저장합니다. 주석을 페이지에 합치거나(플래튼) 편집 가능한 PDF 주석으로 남길 수 있습니다.",
            "[이미지]: 페이지별 PNG/JPEG/TIFF로 저장합니다. [.fdesk]: 원본과 편집 내용을 하나의 패키지로 저장합니다(.zip으로 바꾸면 원본 PDF를 꺼낼 수 있음).",
            "카드를 탐색기나 바탕화면으로 끌어내면 PDF로 복사됩니다. 이 PDF는 어디서나 일반 PDF로 열리고, 다시 FastDesk로 끌어오면 주석·묶음을 이어서 편집할 수 있습니다. Shift를 누른 채 끌면 .fdesk로 복사됩니다.",
        ]),
        new("협업 · 문서 주고받기",
        [
            "캔버스 공유: 폴더를 우클릭 → [협업자와 이 캔버스 공유]를 켜면 같은 네트워크의 협업자 폴더 창 [공유 › ○○님의 캔버스]에 그 캔버스가 실시간으로 보입니다. 상대는 카드·페이지를 보고 미리보기할 수 있고, [내 캔버스로 가져오기]로 복사해 가서 편집합니다. 내 원본은 바뀌지 않습니다.",
            "[공유] 탭 → [협업자]에서 같이 일할 사람을 초대합니다. 같은 네트워크(사무실·집)의 FastDesk는 [같은 네트워크] 탭에 자동으로 나타나고 [협업 초대]를 누르면 됩니다.",
            "멀리 있는 사람은 [이메일로 초대]로 초대 코드를 메일로 보냅니다. 받은 사람은 [초대 코드 입력]에 메일 내용을 붙여넣고 수락합니다. 바로 연결되지 않으면 수락 코드가 만들어지니, 그것을 다시 메일로 보내 붙여넣게 하면 연결됩니다.",
            "문서를 우클릭 → [보내기] → 협업자를 고르면 보내집니다. 메시지와 형식(편집 가능한 FastDesk 문서 / PDF)을 고를 수 있고, 상대가 꺼져 있으면 연결될 때 자동으로 전송됩니다.",
            "받은 문서는 폴더 창의 [공유 › 받은 문서]에, 보낸 문서의 사본은 [보낸 문서]에 보관됩니다. 새 문서는 숫자로 표시되고, 받은 문서를 우클릭 → [보낸 사람에게 회신]으로 바로 답장합니다.",
            "같은 네트워크가 아니면 [보내기 옵션] → [공유 파일로 저장]으로 .fdshare 파일을 만들어 이메일·메신저·USB로 전달하세요. 받는 사람만 열 수 있고, 더블클릭하거나 데스크에 끌어놓으면 [받은 문서]로 들어갑니다.",
            "문서는 종단간 암호화되어 서버를 거치지 않고 전송됩니다. 협업자 창의 보안 확인 코드가 서로 같으면 안전하게 연결된 것입니다. 원치 않는 상대는 [차단]할 수 있습니다.",
        ]),
        new("협업자 맺기 · 단계별",
        [
            "협업자 창 여는 법: 리본 [공유] 탭 → [협업자], 또는 왼쪽 폴더 창의 [공유 › 협업자]. 창 위쪽에 [이메일로 초대…] [초대 코드 입력…] [같은 네트워크에서 찾기] 버튼이 있습니다.",
            "① 같은 네트워크에서 찾기 (같은 사무실·집 공유기): 두 PC 모두 FastDesk를 켜 둡니다. 처음 실행할 때 Windows 방화벽 창이 뜨면 [개인 네트워크] 허용을 누르세요(설치판은 자동 등록).",
            "[같은 네트워크에서 찾기]를 누르면 몇 초 안에 상대 FastDesk가 목록에 나타납니다. [협업 초대] → 메시지(선택)를 쓰고 보내면, 상대 화면에 초대 창이 바로 뜨고 [예]를 누르면 연결이 끝납니다([취소]하면 나중에 협업자 창에서 [수락]).",
            "목록에 아무도 없으면: 상대도 FastDesk를 실행 중인지, [내 정보] 탭의 [공유 사용]이 켜져 있는지, 방화벽에서 허용했는지, 와이파이가 \"공용 네트워크\"로 되어 있지 않은지 확인하세요.",
            "② 이메일로 초대 (다른 장소): [이메일로 초대…] → 받는 사람 이름·이메일·메시지 → [초대 만들기]. 초대 코드(FDINV1.…)와 설치 링크가 담긴 안내문이 나오면 [메일 쓰기]로 보내거나 [복사]해서 메신저에 붙여넣습니다. 상대가 수락할 때까지 \"초대함 · 수락 대기\"로 표시됩니다.",
            "③ 초대 코드 입력 (초대를 받은 사람): 받은 메일의 코드를 복사해(메일 내용 전체도 됩니다) [초대 코드 입력…]에 붙여넣고 [수락]합니다. 초대한 사람의 FastDesk에 바로 닿으면 그 자리에서 연결이 끝납니다.",
            "바로 닿지 않으면 수락 코드(FDACC1.…)가 나옵니다. 이것을 초대한 사람에게 메일로 보내고, 초대한 사람이 [초대 코드 입력…]에 붙여넣으면 연결이 끝납니다.",
            "연결되면 \"연결됨 · 온라인\"으로 표시됩니다. 두 사람 화면의 보안 확인 코드(XXXX-XXXX-XXXX)가 같으면 안전하게 연결된 것입니다. 이후 문서 우클릭 → [보내기], 또는 폴더 우클릭 → [협업자와 이 캔버스 공유]를 쓸 수 있습니다.",
            "채팅: 리본 [공유] → [채팅] 또는 상단 빠른 아이콘의 말풍선. 왼쪽에서 협업자를 고르고 입력한 뒤 Enter로 보냅니다(Shift+Enter 줄 바꿈). 클립 버튼이나 끌어 놓기로 캔버스의 문서·파일을 대화 중에 바로 보낼 수 있고, 주고받은 문서는 대화 안에 함께 표시됩니다(누르면 캔버스에서 보여 줌). 서버 없이 암호화되어 직접 전달되며, 상대가 꺼져 있으면 켜질 때 전달됩니다.",
        ]),
        new("작업 요령",
        [
            "문서를 선택하고 Ctrl+휠을 돌리면 그 문서를 중심으로 확대/축소됩니다. Ctrl을 누른 채 끌면 복사됩니다(Ctrl+D도 복사).",
            "문서가 겹쳐 있는 곳에 마우스를 올리면 커서 끝에 빨간 점이 생기고, 그 점이 가리키는 문서에 빨간 테두리가 표시됩니다. 클릭하면 그 문서가 선택됩니다. 문서 둘레의 빈 곳은 아래 문서를 가리지 않습니다.",
            "묶음 문서와 여러 페이지 문서의 카드는 왼쪽 위에 클립이 붙어 있고, 위쪽의 ‹ 1/10 › 작은 화살표를 누르면 카드에 보이는 페이지가 넘어갑니다(미리보기도 같이, 열면 그 페이지부터).",
            "카드를 다른 카드 위로 끌면 아래 카드가 어두워지며 묶을 곳을 보여 줍니다. 끈 문서가 1번, 아래 문서가 2번이 되고, 묶음 위로 더 끌어오면 뒤에 차례로 붙습니다.",
            "[미리보기](Ctrl+P)를 켜면 선택한 문서·묶음을 오른쪽에서 휠이나 ←/→로 넘겨 봅니다. 왼쪽 위 ☰ 버튼(Ctrl+B)으로 폴더 창을 닫고 엽니다.",
            "뷰어의 도구(포스트잇·형광펜·사각형…)를 우클릭하면 배경색·투명도·모양·선 색·선 종류·채우기 등 옵션이 열립니다. 주석을 우클릭 → [속성…]으로 이미 그린 주석도 바꿀 수 있습니다.",
            "휴지통에서는 Del 또는 우클릭 → [영구 삭제]로 지우고, 휴지통을 우클릭 → [휴지통 비우기]로 모두 지웁니다.",
        ]),
        new("설정 · 리본",
        [
            "[파일 → 설정…]에서 언어(시스템·한국어·English·日本語·Español·中文), 테마(기본·다크·맥·아이폰·갤럭시·종이·부드러운 다크·스무스 다크·연한 다크·미드나잇·민트·라벤더), 감시 폴더, 프린터, OCR을 바꿉니다. [보기] 메뉴에서도 테마와 언어를 바로 고를 수 있습니다.",
            "모양: [설정 → 일반]에서 캔버스 바탕(점·줄·모눈종이·십자·공책 줄·없음), 화면 고정 모양(슬라이드 스위치·자물쇠 단추·동그란 자물쇠 아이콘·기본 체크박스), 메뉴 아이콘(아이콘만·버튼식·타일식)을 고르면 바로 바뀝니다.",
            "위쪽 탭(파일·홈·편집·폴더·보기·내 메뉴·도움말)을 누르면 아이콘 리본이 바뀝니다. 선택된 탭을 다시 누르면 리본이 접힙니다(Ctrl+F1).",
            "아이콘을 우클릭 → [빠른 실행 도구 모음에 추가]로 오른쪽 위 빠른 실행 아이콘에 등록하고, 우클릭으로 제거·이동합니다. [내 메뉴 → 새 단축 아이콘]으로 프로그램·파일·폴더·웹 주소·FastDesk 폴더를 여는 나만의 아이콘을 만들 수 있습니다.",
        ]),
    ],
    "단축키",
    [
        ("Ctrl+Z / Ctrl+Y", "실행취소 / 다시실행"),
        ("Ctrl+A", "모두 선택"),
        ("Ctrl+F", "검색"),
        ("Enter", "선택한 문서 열기"),
        ("F2", "이름 바꾸기"),
        ("Del", "휴지통으로 (휴지통: 영구 삭제 · 뷰어: 선택한 주석 삭제)"),
        ("Ctrl+ + / Ctrl+ -", "확대 / 축소"),
        ("Ctrl+휠 · 휠 · 휠 버튼 드래그", "확대/축소 · 위아래 이동 · 화면 이동"),
        ("우클릭 → 빈 페이지 만들기…", "용지 크기를 골라 빈 문서 만들기"),
        ("PageUp / PageDown", "뷰어: 이전 / 다음 페이지"),
        ("Ctrl+Home / Ctrl+End", "뷰어: 첫 / 마지막 페이지"),
        ("Esc", "뷰어: 선택 도구로 돌아가기"),
        ("F1", "도움말"),
        ("Ctrl+F1", "리본 접기 / 펼치기"),
        ("Ctrl+D · Ctrl+드래그", "복사"),
        ("Ctrl+Shift+S", "한 장씩 분할 (묶음 · 여러 페이지 문서)"),
        ("Ctrl+Shift+N", "N쪽씩 분할"),
        ("Ctrl+M", "하나로 합치기"),
        ("Ctrl+G / Ctrl+Shift+G", "묶기 / 풀기"),
        ("Ctrl+R / Ctrl+L", "오른쪽 / 왼쪽으로 회전 (선택한 문서의 모든 페이지)"),
        ("Ctrl+P", "미리보기 열기 / 닫기"),
        ("Space / Shift+Space", "미리보기: 다음 / 이전 페이지"),
        ("Alt+Enter", "등록정보"),
        ("Ctrl+C / Ctrl+V", "복사 (탐색기 · 바탕화면에 붙여넣기) / 붙여넣기"),
        ("Ctrl+B", "폴더 창 열기 / 닫기"),
        ("Ctrl+C / X / V", "뷰어: 주석 복사 / 잘라내기 / 붙여넣기"),
        ("화면 고정", "위쪽의 [화면 고정]을 체크하면 지금 배율(예: 20%)로 캔버스 확대 / 축소가 고정됩니다 — 스크롤은 됩니다"),
        ("Ctrl+P", "뷰어: 인쇄"),
    ],
    "제작: 허경수 · www.herks.co.kr");

    private static readonly Guide En = new("Help",
    [
        new("Getting started",
        [
            "Pick the workspace, your folders, the virtual printer inbox, linked folders, tags or the trash in the folder tree on the left.",
            "This PC: open This PC in the folder tree to browse Desktop, Documents, Downloads, Pictures and every drive as an Explorer-style tree. Choose a folder to list its files; double-click a file (or Import selected files to desk) to bring it into the workspace, double-click a folder in the list to go into it. Right-click a folder → Open in Explorer / Import all documents in this folder / Add as link folder.",
            "Opening files: double-click a PDF or picture in the list to look at it in the FastDesk viewer without importing it (it goes away when the viewer closes); Excel, text and other files open in their own program. Import selected files to desk sends little notes flying to Workspace in the folder pane so you can see where they went.",
            "Documents sit on the desk as cards. Drag PDFs or images in from Explorer, or use File → Import.",
            "Double-click a card (or press Enter) to open the viewer. Original files are never modified — every edit is stored as a recipe.",
        ]),
        new("Working on the desk",
        [
            "Ctrl+wheel: zoom · wheel: scroll up/down (Shift+wheel: sideways) · drag with the wheel button (or Space) held: move the desk the way you drag · double-click the wheel button: show all. The desk is closed on the left and top.",
            "Drag on empty space to select several cards; Ctrl/Shift+click adds to or removes from the selection.",
            "Use Grid / Stack in the dock and the sort order (name, date, page count) to arrange cards automatically.",
        ]),
        new("Bind · Unbind · Merge",
        [
            "Drop a card onto another card, or select several and click Bind, to make a binder.",
            "Unbind spreads the documents of a binder diagonally, slightly overlapping.",
            "Merge combines everything into one document; Split cuts every N pages. Each page keeps its own paper size.",
        ]),
        new("Page editing and annotations (viewer)",
        [
            "Rotate, crop, insert / replace / delete / extract pages, split from the current page and add page numbers. Drag thumbnails on the left to reorder.",
            "Tools: sticky note, highlighter, text, rectangle / ellipse / line / arrow, stamps (approval, date, image) and white masking.",
            "Stamp bar (just below the top bar): every stamp is listed as a preview icon; click one to stamp with it right away. Copy a seal or signature picture and press Ctrl+V in the viewer (or Paste) to register it as a new stamp, with its white background made transparent. Add… or dropping a picture file works too; right-click an icon to rename or remove it.",
            "Copy area: pick Copy area in the viewer's tools, drag over the page to choose an area, then Ctrl+C (or right-click → Copy selected area). It is copied as a picture exactly as shown, annotations and masks included. Open another document and press Ctrl+V to paste it at the same size (drag to move, right-click → Properties to resize); Word, Excel, messengers and other programs paste it as a picture too. Pictures copied elsewhere also paste onto the page with Ctrl+V (whatever tool is chosen — to make a stamp use Paste / Add… on the stamp bar). Drag the square handles on a pasted picture's corners and sides to resize it (it grows or shrinks in the direction you pull; hold Ctrl to keep its proportions).",
            "Drawing aids: while drawing rectangles, ellipses or masks Shift = square / circle, Ctrl = from the centre (both = square / circle around the point). Lines and arrows: Shift snaps to 0° / 45° / 90°, Ctrl to 15° steps. Colours: More colours → Edit colours ▸ (spectrum, brightness, RGB) beside the colour dots, and the eyedropper picks a colour from the page. Stamps: select one and turn it with ↺ ↻ on the stamp bar (15°, Shift: 90°); click the angle to set it back to 0°; Rotation is also in its properties.",
            "Turned pages: text, stamps, post-its and pasted pictures added to a turned page always go in upright as seen on screen, and each can be turned on its own with ↺ ↻ on the stamp bar or Rotation in its properties. Text takes any font installed on the PC (Font in its properties). Pasted pictures have Opacity in their properties. Ctrl+drag a stamp, shape, line, text … to drop a copy.",
            "Print from the viewer: the printer button at the top right (or Ctrl+P, or right-click the page → Print…) opens the Windows print dialog. Choose the printer, copies and all pages / current page / selected pages / a page range; pages print exactly as shown (annotations, masks, rotation, crop, page numbers) at 300 dpi, turned to the paper's orientation and shrunk to fit only when larger than the paper.",
            "Anchor / sleeve count (aiwa): right-click a drawing PDF card → Drawing count (aiwa) → Anchor count… / Sleeve count…, or Home → Drawing count on the ribbon. The same engine as aiwa finds the legend and grid lines, counts by kind (sleeves also by wall thickness) and marks each symbol with a coloured circle. Click a circle to remove it or change its kind, click an empty spot to add one; corrected shapes are kept as samples on this PC and used for later drawings. Copy table (for Excel), Print, and Place result on canvas (an A3 PDF on the desk). CAD PDFs only (needs the WebView2 runtime).",
            "In the viewer, the Anchor count / Sleeve count buttons at the top (or right-click the page → Drawing count (aiwa)) count the page you are looking at. Compare JWW / DXF… opens the drawing's JWW or DXF file and shows PDF / CAD quantities per kind with the difference; places that differ get big black circles. Right-click a stamp icon in the stamp bar to edit it, change its picture, remove it or hide the bar; Show stamp bar in the tools below brings a hidden bar back.",
            "Text tool: click the page and type right there (a caret blinks where you clicked). Enter = apply, Shift+Enter = new line, Esc = cancel. Scrolling past the end of a page turns to the next one (up: the previous one); Ctrl+wheel zooms.",
            "Viewer wheel: the wheel alone turns one page per notch, Ctrl+wheel zooms, Shift+wheel scrolls sideways; drag a zoomed page to move it.",
            "Card size: cards on the canvas are drawn in proportion to their paper (A4 is half of A3). A binder shows at its first page's size; unbound documents return to their own sizes. Drawings larger than A3 are shown at A3 size.",
            "Upright: unbinding or splitting turns pages whose content lies sideways so they read upright (from the text direction in PDFs with text, by Windows OCR for scans). Ctrl+Z undoes it; switch it off in Settings → General → Upright.",
            "Right-click a card → Turn content upright to check again at any time. Scans are read with every installed Windows OCR language (Japanese, Korean, English …), so Japanese documents need the Japanese OCR language pack. Printing to the FastDesk printer while FastDesk is closed starts it and places the printout on the canvas.",
            "Upright check: when the check finishes, every page is shown as a thumbnail as it now stands. Pages turned automatically are marked blue; pages whose direction could not be told (drawings, photos with little text) are framed in orange (pages stay in their order) — click turns a page 90° right, right-click 90° left.",
            "How the direction is found: ① the direction of the text inside the PDF → ② an AI model that judges the page from its look (built into FastDesk, works without internet or Japanese OCR, turns a page only when sure) → ③ Windows OCR (only when it agrees with the model) → anything still unclear stays in the check window in an orange frame.",
            "On / off: unbinding and splitting turn pages upright only while the Upright switch beside Lock view at the top is on; when it is off they are just unbound / split (right-click a card → Turn content upright when needed).",
            "Printouts: while the switch is on, documents printed to FastDesk from other programs arrive already upright, turned by their text direction before they are placed (picture-only printouts are turned quietly by the AI model right after they arrive).",
            "Annotations are a layer over the original, so they can always be moved, edited or deleted; Ctrl+Z / Ctrl+Y undo and redo.",
        ]),
        new("Printing and the FastDesk printer",
        [
            "Right-click a card → Print → Print to FastDesk to place a PDF with the annotations burned in next to the original (a binder prints as one PDF of all its pages).",
            "Change paper: right-click a card → A4 ↔ A3 (or Home → Tools → Change paper) puts a copy next to the original fitted to the other paper — an A4 document on A3, an A3 one on A4 (annotations included, orientation kept, Ctrl+Z to undo). Choose the two papers (e.g. B5 ↔ B4) in Settings → General → Change paper.",
            "Install the Windows printer with File → Install FastDesk Printer…; then any app (browser, Excel, …) can print to \"FastDesk\" and the job lands on the desk you are viewing. Every print arrives as its own document; a multi-page print stays together as one.",
            "If \"FastDesk\" is missing from a print dialog, use File → Settings… → FastDesk virtual printer → Install / Repair, or double-click FastDeskPrinter.exe in the install folder; a failure shows the reason. Afterwards close and reopen any print dialog that was open.",
            "Print → Print to Default Printer… sends the document to a real printer.",
        ]),
        new("Search and OCR",
        [
            "The search field at the top (Ctrl+F) finds file names, tags and page text at once.",
            "Run OCR on scanned documents to make their text searchable. Tesseract is used when installed, Windows OCR otherwise.",
            "OCR Library: every document recognized by OCR is listed under OCR Library in the folder pane (text a PDF already contained is not). Choose one to read its text page by page, copy it, save it as a .txt file (or all of them), open the document or recognize it again. The text is stored with the document in the FastDesk database (recipe.db).",
            "DocuWorks documents (.xdw/.xbd): drop them on the canvas or import them (also from This PC) and the installed DocuWorks or free DocuWorks Viewer Light prints them to the FastDesk printer, so they arrive as PDFs (FastDesk does not read the format itself). DocuWorks annotations are printed into the pages.",
        ]),
        new("Export and sharing",
        [
            "PDF: save as standard PDF, with annotations flattened into the page or kept as editable PDF annotations.",
            "Images: save each page as PNG / JPEG / TIFF. .fdesk: save originals and edits as one package (rename it to .zip to get the original PDFs).",
            "Drag cards to Explorer or the desktop to copy them as PDFs. They open as normal PDFs anywhere, and dragged back into FastDesk their annotations and binders are editable again. Hold Shift to copy them as .fdesk.",
        ]),
        new("Collaboration · exchanging documents",
        [
            "Canvas sharing: right-click a folder → [Share this canvas with collaborators]. Collaborators on the same network then see it live under [Shared › …'s canvas] in their folder pane: they can browse and preview cards and pages, and [Copy to my canvas] to edit a copy. Your originals never change.",
            "[Share] tab → [Collaborators] to invite people you work with. FastDesk on the same network (office · home) shows up in the [Same network] tab — just click [Collaboration invite].",
            "For someone far away, [Invite by e-mail] sends an invite code. They paste the e-mail into [Enter invite code] and accept. If FastDesk can't connect directly an acceptance code is made; they e-mail it back and you paste it to finish.",
            "Right-click a document → [Send] → choose a collaborator. Add a message and pick the format (editable FastDesk document / PDF). If they're offline it is delivered automatically when they connect.",
            "Received documents go into [Share › Received] in the folder pane and a copy of what you send is kept in [Sent]. New documents show a count; right-click a received document → [Reply to sender] to answer.",
            "Not on the same network? Use [Send options] → [Save as share file] to make a .fdshare file and pass it on by e-mail, messenger or USB. Only the recipient can open it — double-click it or drop it on the desk and it goes into [Received].",
            "Documents are end-to-end encrypted and never pass through a server. If the security code in the collaborators window matches on both sides, the connection is secure. You can [Block] unwanted senders.",
        ]),
        new("Connecting with collaborators · step by step",
        [
            "Opening the collaborators window: ribbon [Share] tab → [Collaborators], or [Share › Collaborators] in the folder pane. At the top are [Invite by e-mail…], [Enter invite code…] and [Find on my network].",
            "① Find on this network (same office / home router): keep FastDesk running on both PCs. The first time, if a Windows Firewall prompt appears, allow it for [Private networks] (the installer adds the rule automatically).",
            "Click [Find on my network]; within a few seconds the other FastDesk appears in the list. Click [Collaboration invite], add a message if you like and send. An invitation pops up on their screen right away; [Yes] connects you ([Cancel] = accept later in the collaborators window).",
            "Nobody listed? Check that FastDesk is running on the other PC, that [Enable sharing] is on in the [My profile] tab, that the firewall allowed it, and that the Wi-Fi is not set to a \"Public network\".",
            "② Invite by e-mail (different place): [Invite by e-mail…] → name, e-mail, message → [Create invitation]. A text with the invite code (FDINV1.…) and the download link appears: [Write e-mail] sends it, or [Copy] it into a messenger. Until they accept it shows \"Invited · waiting\".",
            "③ Enter invite code (the invited person): copy the code from the mail (the whole mail text works too), paste it into [Enter invite code…] and [Accept]. If the inviter's FastDesk can be reached, you are connected on the spot.",
            "If not, a reply code (FDACC1.…) appears. Send it back by e-mail; the inviter pastes it into [Enter invite code…] and the connection is complete.",
            "Once connected it shows \"Connected · online\". When the security codes (XXXX-XXXX-XXXX) on both screens match, the connection is safe. Then right-click a document → [Send], or right-click a folder → [Share this canvas with collaborators].",
            "Chat: Share tab → Chat, or the speech bubble in the quick bar. Pick a collaborator on the left, type and press Enter (Shift+Enter for a new line). Send documents or files during the conversation with the paper-clip button or by dropping them in; documents sent either way appear in the conversation (click one to show it on the canvas). Messages go directly, encrypted, without a server, and wait if the other side is off.",
        ]),
        new("Tips",
        [
            "Select a card and turn Ctrl+wheel to zoom around that card. Hold Ctrl while dragging to copy (Ctrl+D copies too).",
            "Where cards overlap, a red dot marks the cursor tip and the card it points at gets a red outline; clicking selects exactly that card. The empty margin around a card no longer hides the card underneath.",
            "Binder and multi-page cards carry a paper clip on the top-left. On them, the tiny ‹ 1/10 › arrows on top turn the page the card shows (the preview follows; opening starts at that page).",
            "Drag cards onto another card: the card underneath darkens to show where they will be bound. The dragged document becomes no. 1 and the one underneath no. 2; more cards dragged onto the binder are added in order.",
            "Turn on Preview (Ctrl+P) to page through the selected document or binder on the right with the wheel or ←/→. The ☰ button at the top left (Ctrl+B) hides and shows the folder pane.",
            "Right-click a viewer tool (post-it, highlighter, rectangle…) for its options: background, opacity, shape, line colour and style, fill and more. Right-click an annotation → Properties… to change one you already drew.",
            "In the Trash, press Del or right-click → Delete Permanently; right-click the Trash → Empty Trash to remove everything.",
        ]),
        new("Settings · ribbon",
        [
            "File → Settings… changes the language, theme (Default, Dark, Mac, iPhone, Galaxy, Paper, Soft dark, Smooth dark, Dim dark, Midnight, Mint, Lavender), watched folders, printer and OCR. Theme and language are also in the View menu.",
            "Look: in Settings → General choose the canvas background (dots, lines, graph paper, crosses, ruled, none), the Lock view look (slide switch, lock button, round lock icon, plain checkbox) and the menu icons (icons only, buttons, tiles); changes apply at once.",
            "Click a tab (File · Home · Edit · Folder · View · My Menu · Help) to switch the icon ribbon; click the selected tab again to collapse it (Ctrl+F1).",
            "Right-click any icon → Add to Quick Access Toolbar to pin it top right; right-click there to remove or move it. My Menu → New Shortcut creates your own icons that open a program, file, folder, web address or FastDesk folder.",
        ]),
    ],
    "Keyboard shortcuts",
    [
        ("Ctrl+Z / Ctrl+Y", "Undo / Redo"),
        ("Ctrl+A", "Select all"),
        ("Ctrl+F", "Search"),
        ("Enter", "Open the selected document"),
        ("F2", "Rename"),
        ("Del", "Move to trash (in the Trash: delete permanently · viewer: delete the selected annotation)"),
        ("Ctrl+ + / Ctrl+ -", "Zoom in / out"),
        ("Ctrl+wheel · wheel · wheel-button drag", "Zoom · scroll · pan"),
        ("Right-click → New Blank Page…", "Blank document in the paper size you choose"),
        ("PageUp / PageDown", "Viewer: previous / next page"),
        ("Ctrl+Home / Ctrl+End", "Viewer: first / last page"),
        ("Esc", "Viewer: back to the select tool"),
        ("F1", "Help"),
        ("Ctrl+F1", "Collapse / expand the ribbon"),
        ("Ctrl+D · Ctrl+drag", "Copy"),
        ("Ctrl+Shift+S", "Split into single pages (binders · multi-page documents)"),
        ("Ctrl+Shift+N", "Split every N pages"),
        ("Ctrl+M", "Merge into one"),
        ("Ctrl+G / Ctrl+Shift+G", "Bind / Unbind"),
        ("Ctrl+R / Ctrl+L", "Rotate right / left (all pages of the selected documents)"),
        ("Ctrl+P", "Show / hide preview"),
        ("Space / Shift+Space", "Preview: next / previous page"),
        ("Alt+Enter", "Properties"),
        ("Ctrl+C / Ctrl+V", "Copy (paste in Explorer or on the desktop) / paste"),
        ("Ctrl+B", "Show / hide the folder pane"),
        ("Ctrl+C / X / V", "Viewer: copy / cut / paste annotation"),
        ("Lock view", "Tick Lock view at the top to keep the canvas at its current zoom (e.g. 20%); scrolling still works"),
        ("Ctrl+P", "Viewer: print"),
    ],
    "Made by 허경수 · www.herks.co.kr");

    private static readonly Guide Ja = new("ヘルプ",
    [
        new("はじめに",
        [
            "左のフォルダーツリーでワークスペース、ユーザーフォルダー、仮想プリンター受信トレイ、リンクフォルダー、タグ、ごみ箱を選びます。",
            "PC: フォルダーツリーの [PC] を開くと、デスクトップ・ドキュメント・ダウンロード・ピクチャとすべてのドライブがエクスプローラーのようにツリーで表示されます。フォルダーを選ぶと中のファイルが一覧になり、ファイルをダブルクリック (または [選択ファイルをデスクへ取り込む]) でワークスペースに取り込みます。一覧のフォルダーをダブルクリックするとその中へ移動します。フォルダーを右クリック → エクスプローラーで開く / このフォルダーの文書をすべて取り込む / リンク フォルダーとして追加。",
            "ファイルを開く: 一覧の PDF・画像をダブルクリックすると、取り込まずに FastDesk ビューアーで表示します (ビューアーを閉じると消えます)。Excel・テキストなどはそのファイルのプログラムで開きます。[選択ファイルをデスクに取り込む] を押すと、メモが左のワークスペースへ飛んで取り込み先を知らせます。",
            "文書はデスク上にカードとして置かれます。エクスプローラーから PDF や画像をドラッグするか、[ファイル → インポート] で追加します。",
            "カードをダブルクリック (または Enter) するとビューアーが開きます。原本ファイルは変更されず、編集はすべてレシピとして記録されます。",
        ]),
        new("デスクの操作",
        [
            "Ctrl+ホイール: 拡大/縮小 · ホイール: 上下に移動 (Shift+ホイール: 左右) · ホイールボタン (または Space) を押したままドラッグ: ドラッグした方向に画面移動 · ホイールボタンをダブルクリック: 全体表示。デスクの左端と上端は閉じています。",
            "空いている所をドラッグすると複数のカードを選択できます。Ctrl/Shift+クリックで選択を追加・解除します。",
            "ドックの [グリッド]/[重ねる] と並べ替え基準 (名前・日付・ページ数) でカードを自動整列します。",
        ]),
        new("綴じる · ばらす · 結合",
        [
            "カードを別のカードに重ねるか、複数選択して [綴じる] を押すとバインダーになります。",
            "[ばらす] を押すとバインダー内の文書が斜めに少し重なって広がります。",
            "[結合] は 1 つの文書にまとめ、[分割] は N ページごとに分けます。ページごとの用紙サイズはそのまま保たれます。",
        ]),
        new("ページ編集と注釈 (ビューアー)",
        [
            "回転、トリミング、ページの挿入・置換・削除・抽出、現在のページからの分割、ページ番号の追加ができます。左のサムネイルをドラッグして順序を変えます。",
            "ツール: 付箋、蛍光ペン、テキスト、四角形・楕円・直線・矢印、スタンプ (承認・日付・画像)、ホワイトマスク。",
            "スタンプ バー (上部バーのすぐ下): すべてのスタンプがプレビュー アイコンで並び、クリックするとすぐそのスタンプを押せます。印鑑やサインの画像をコピーしてビューアーで Ctrl+V (または [貼り付け]) を押すと、白い背景を透明にして新しいスタンプとして登録されます。[追加…] や画像ファイルのドロップでも登録でき、アイコンを右クリックすると名前の変更・削除ができます。",
            "範囲コピー: ビューアーのツールで [範囲コピー] を選び、ページをドラッグして範囲を決めてから Ctrl+C (または右クリック → 選択範囲をコピー)。注釈やマスクも表示どおり画像としてコピーされます。別の文書をビューアーで開いて Ctrl+V を押すと同じサイズで貼り付けられ (ドラッグで移動、右クリック → プロパティでサイズ変更)、Word・Excel・メッセンジャーなど他のアプリにも画像として貼り付けられます。ほかでコピーした画像も Ctrl+V でページに貼り付けられます (どのツールでも貼り付けのみ — スタンプ登録はスタンプ バーの [貼り付け]・[追加…] で)。貼り付けた画像は角と辺の四角いハンドルをドラッグして大きさを変えます (引っ張った方向にだけ伸び縮みし、Ctrl を押しながらだと縦横の比率を保ったまま拡大・縮小)。",
            "描画の補助: 四角形・楕円・マスキングを描く時 Shift = 正方形・正円、Ctrl = 押した点を中心に (両方 = 中心基準の正方形・正円)。直線・矢印は Shift = 0°・45°・90° に揃え、Ctrl = 15° 刻み。色は色の点の隣の [その他の色 → 色の編集 ▸] でスペクトル・明るさ・RGB から選べ、スポイトでページの色を取れます。スタンプは選択してスタンプ バーの ↺ ↻ で 15° ずつ (Shift: 90°) 回転、角度の数字をクリックで 0°。プロパティの [回転] でも変えられます。",
            "回転したページ: 回転した文書に入れる文字・スタンプ・付箋・貼り付けた画像は常に画面で正しい向きに入り、1 つずつ選んでスタンプ バーの ↺ ↻ またはプロパティの [回転] で個別に回転できます。テキストはプロパティの [フォント] で PC にインストールされたフォントを選べます。貼り付けた画像はプロパティの [透明度] で透かせます。Ctrl を押しながらスタンプ・図形・線・テキストなどをドラッグするとコピーが置かれます。",
            "ビューアーで印刷: ビューアー右上のプリンターボタン (または Ctrl+P、ページを右クリック → 印刷…) で Windows の印刷画面を開きます。プリンター・部数と、すべてのページ / 現在のページ / 選択したページ / ページ範囲を選べます。注釈・マスキング・回転・トリミング・ページ番号は表示どおり 300 dpi で印刷され、ページは用紙の向きに合わせて回転し、用紙より大きい場合だけ縮小して中央に置きます。",
            "アンカー・スリーブ算出 (aiwa): 図面 PDF のカードを右クリック → [図面 算出 (aiwa) → アンカー算出… / スリーブ算出…]、またはリボン [ホーム → 図面 算出]。aiwa と同じ 算出エンジンが 凡例・通り芯を 見つけて 種類別に (スリーブは 壁厚別にも) 数え、記号に 色の丸を 付けます。丸を押すと 外す・種類の変更、空いた所を押すと 追加。直した形は 見本として この PC に 保存され、次の図面から 使われます。[表を 複写] (Excel 用)・[印刷]・[キャンバスに 結果を 置く] (A3 の PDF をデスクに)。CAD から出した PDF のみ (WebView2 ランタイムが必要)。",
            "ビューアーでは 上の [アンカー算出] [スリーブ算出] ボタン、または ページの右クリック → [図面 算出 (aiwa)] で 見ている ページを すぐ 数えます。[JWW・DXF と 比べる…] で 同じ図面の JWW・DXF を開くと 種類別の PDF / CAD の数と 差を 表に出し、位置の違う所を 黒の大きい丸で 示します。スタンプ バーの アイコンを右クリックすると 編集・画像の変更・削除・スタンプ バーを隠す ができ、隠したバーは 下のツールの [スタンプ バーを表示] で 戻せます。",
            "テキストツール: ページをクリックするとその位置でカーソルが点滅し、そのまま入力できます。Enter = 確定、Shift+Enter = 改行、Esc = 取消。ホイールでページの端を越えると次のページへ (上へは前のページへ)、Ctrl+ホイールで拡大/縮小。",
            "ビューアーのホイール: ホイールだけで 1 目盛り 1 ページめくり、Ctrl+ホイールで拡大/縮小、Shift+ホイールで左右に移動します。拡大したページはドラッグで動かします。",
            "カードの大きさ: キャンバスのカードは実際の用紙サイズに比例して表示されます (A4 は A3 の半分)。束は 1 枚目の大きさ、解除すると各自の用紙サイズに戻ります。A3 より大きい図面は A3 の大きさで表示します。",
            "正しい向き: 束を解除・分割すると、横向きの内容のページを自動で回転して正しく見えるようにします (文字のある PDF は文字の向き、スキャンは Windows OCR で判断)。Ctrl+Z で元に戻せ、[設定 → 一般 → 正しい向き] でオフにできます。",
            "カードを右クリック → 内容を正しい向きに でいつでも再確認できます。スキャンはインストール済みのすべての Windows OCR 言語 (日本語・韓国語・英語など) で読むため、日本語の文書には日本語 OCR (言語パック) が必要です。FastDesk が閉じているときに FastDesk プリンターで印刷すると、FastDesk が自動で起動して印刷物をキャンバスに置きます。",
            "正しい向きの確認: 終わるとすべてのページが今の向きのまま小さな画像で表示されます。自動で回転したページは青、向きを判断できなかったページ (文字の少ない図面・写真など) はオレンジ枠で表示され (ページの順番はそのまま)、クリックで右へ 90°、右クリックで左へ 90° 回転します。",
            "向きの判断順: ① PDF 内の文字の向き → ② ページの見た目から向きを判断する AI モデル (FastDesk に内蔵、インターネットや日本語 OCR なしで動作、確実な時だけ回転) → ③ Windows OCR (モデルと答えが同じ時だけ) → それでも曖昧なら確認ウィンドウにオレンジ枠で残します。",
            "オン / オフ: 上部の [表示を固定] の隣の [正しい向き] スイッチがオンの時だけ、解除・分割でページを正しい向きにします。オフならそのまま解除・分割します (必要ならカードを右クリック → 内容を正しい向きに)。",
            "印刷物: スイッチがオンなら、他のプログラムから FastDesk に印刷した文書もキャンバスに置かれる前に文字の向きで正しい向きになって届きます (文字情報のない印刷物は届いた直後に AI モデルが静かに正しい向きにします)。",
            "注釈は原本の上に重なるレイヤーなので、いつでも移動・修正・削除でき、Ctrl+Z / Ctrl+Y で元に戻せます。",
        ]),
        new("印刷と FastDesk プリンター",
        [
            "カードを右クリック → [印刷 → FastDesk に印刷] で、注釈を焼き込んだ PDF 文書が元の文書の隣に置かれます (バインダーは全ページで 1 つの PDF)。",
            "用紙を変える: カードを右クリック → [A4 ↔ A3] (または ホーム → ツール → 用紙を変える) で、A4 の文書は A3 に、A3 の文書は A4 に大きさを合わせたコピーの PDF が元の文書の隣に置かれます (注釈込み、縦横の向きはそのまま、Ctrl+Z で取り消し)。2 つの用紙は [設定 → 一般 → 用紙を変える] で B5 ↔ B4 などに変えられます。",
            "[ファイル → FastDesk プリンターをインストール…] で Windows プリンターを入れると、ブラウザーや Excel など、どのアプリからでも「FastDesk」に印刷して表示中のデスクへ送れます。印刷するたびに別々の文書として届き、複数ページならその印刷分だけが 1 つにまとまります。",
            "印刷画面に「FastDesk」が表示されないときは、[ファイル → 設定… → FastDesk 仮想プリンター → インストール / 修復] を押すか、インストール先の FastDeskPrinter.exe をダブルクリックしてください。失敗した場合は理由が表示されます。インストール後は開いていた印刷画面を開き直してください。",
            "[印刷 → 既定のプリンターで印刷…] は実際のプリンターに送ります。",
        ]),
        new("検索と OCR",
        [
            "上部の検索欄 (Ctrl+F) でファイル名・タグ・本文をまとめて検索します。",
            "スキャン文書は [OCR] で文字認識すると本文検索できます。Tesseract があれば Tesseract、なければ Windows OCR を使います。",
            "OCR 保管庫: フォルダー ペインの [OCR 保管庫] に OCR で認識した文書がすべて集まります (PDF に元からある文字は除く)。文書を選ぶと認識したテキストをページごとに表示し、コピー・テキスト ファイル (.txt) に保存・すべて保存・文書を開く・再認識ができます。テキストは文書と一緒に FastDesk のデータベース (recipe.db) に保存されます。",
            "DocuWorks 文書 (.xdw/.xbd): キャンバスにドロップするか取り込む (PC 一覧からも可) と、インストール済みの DocuWorks または無料の DocuWorks Viewer Light が FastDesk プリンターに印刷し、PDF としてキャンバスに置かれます (FastDesk は形式を直接読みません)。DocuWorks の注釈はページに印刷されます。",
        ]),
        new("書き出しと共有",
        [
            "[PDF]: 標準 PDF で保存します。注釈をページに統合 (フラット化) するか、編集可能な PDF 注釈として残せます。",
            "[画像]: ページごとに PNG/JPEG/TIFF で保存します。[.fdesk]: 原本と編集内容を 1 つのパッケージに保存します (.zip に変えると原本 PDF を取り出せます)。",
            "カードをエクスプローラーやデスクトップへドラッグすると PDF としてコピーされます。この PDF はどこでも通常の PDF として開け、FastDesk に戻すと注釈やバインダーを続けて編集できます。Shift を押しながらだと .fdesk でコピーされます。",
        ]),
        new("共同作業 · 文書のやり取り",
        [
            "キャンバス共有: フォルダーを右クリック → [このキャンバスを共同作業者と共有] をオンにすると、同じネットワークの共同作業者のフォルダー欄 [共有 › ○○さんのキャンバス] にリアルタイムで表示されます。相手はカードやページを閲覧・プレビューでき、[自分のキャンバスに取り込む] でコピーして編集します。自分の原本は変わりません。",
            "[共有] タブ → [共同作業者] で一緒に作業する人を招待します。同じネットワーク (オフィス · 自宅) の FastDesk は [同じネットワーク] タブに自動で表示され、[共同作業に招待] を押すだけです。",
            "離れた相手には [メールで招待] で招待コードを送ります。受け取った人は [招待コードを入力] にメール本文を貼り付けて承諾します。直接接続できないときは承諾コードが作られるので、それをメールで返してもらい貼り付けると接続されます。",
            "文書を右クリック → [送信] → 共同作業者を選ぶと送信されます。メッセージと形式 (編集可能な FastDesk 文書 / PDF) を選べ、相手がオフラインなら接続時に自動で送られます。",
            "受信した文書はフォルダー ペインの [共有 › 受信済み] に、送信した文書のコピーは [送信済み] に保管されます。新着は数字で表示され、受信文書を右クリック → [送信者に返信] ですぐに返信できます。",
            "同じネットワークでない場合は [送信オプション] → [共有ファイルとして保存] で .fdshare ファイルを作り、メール · メッセンジャー · USB で渡してください。受信者だけが開け、ダブルクリックするかデスクにドロップすると [受信済み] に入ります。",
            "文書はエンドツーエンド暗号化され、サーバーを経由せずに送られます。共同作業者ウィンドウのセキュリティ確認コードが互いに同じなら安全に接続されています。望まない相手は [ブロック] できます。",
        ]),
        new("共同作業者とつながる · 手順",
        [
            "共同作業者ウィンドウの開き方: リボン [共有] タブ → [共同作業者]、またはフォルダー欄の [共有 › 共同作業者]。上部に [メールで招待…] [招待コードを入力…] [同じネットワークで探す] ボタンがあります。",
            "① 同じネットワークで探す (同じ事務所・自宅のルーター): 両方の PC で FastDesk を起動しておきます。初回に Windows ファイアウォールの画面が出たら [プライベート ネットワーク] で許可してください (インストール版は自動登録)。",
            "[同じネットワークで探す] を押すと数秒で相手の FastDesk が一覧に表示されます。[共同作業に招待] → メッセージ (任意) を書いて送ると、相手の画面にすぐ招待が表示され、[はい] で接続完了です ([キャンセル] なら後で共同作業者ウィンドウで [承諾])。",
            "一覧に誰も出ないとき: 相手も FastDesk を起動しているか、[自分の情報] タブの [共有を使う] がオンか、ファイアウォールで許可したか、Wi-Fi が「パブリック ネットワーク」になっていないかを確認してください。",
            "② メールで招待 (別の場所): [メールで招待…] → 相手の名前・メール・メッセージ → [招待を作成]。招待コード (FDINV1.…) とダウンロードリンク入りの文面が出るので、[メールを作成] で送るか [コピー] してメッセンジャーに貼り付けます。承諾されるまで「招待済み · 承諾待ち」と表示されます。",
            "③ 招待コードを入力 (招待された人): 届いたメールのコードをコピーし (メール全文でも可)、[招待コードを入力…] に貼り付けて [承諾] します。招待した人の FastDesk に直接届けば、その場で接続完了です。",
            "届かない場合は承諾コード (FDACC1.…) が表示されます。これを招待した人にメールで送り、招待した人が [招待コードを入力…] に貼り付けると接続完了です。",
            "接続すると「接続済み · オンライン」と表示されます。両方の画面のセキュリティ確認コード (XXXX-XXXX-XXXX) が同じなら安全に接続されています。その後は文書を右クリック → [送信]、またはフォルダーを右クリック → [このキャンバスを共同作業者と共有] が使えます。",
            "チャット: リボン [共有] → [チャット]、またはクイック バーの吹き出し。左側で共同作業者を選び、入力して Enter で送信します (Shift+Enter で改行)。クリップのボタンやドラッグ＆ドロップで、会話中にキャンバスの文書やファイルをそのまま送れます。やり取りした文書は会話の中に表示されます (クリックするとキャンバスで表示)。サーバーを経由せず暗号化して直接届き、相手の電源が切れている場合は起動時に届きます。",
        ]),
        new("使い方のこつ",
        [
            "カードを選択して Ctrl+ホイールを回すと、そのカードを中心に拡大/縮小します。Ctrl を押しながらドラッグするとコピーします (Ctrl+D でもコピー)。",
            "カードが重なっている所にマウスを置くと、カーソルの先に赤い点が表示され、その点が指すカードに赤い枠が付きます。クリックするとそのカードが選択されます。カードの周りの余白は下のカードを隠しません。",
            "バインダーと複数ページ文書のカードは左上にクリップが付きます。カード上部の小さな ‹ 1/10 › 矢印でカードに表示するページをめくれます (プレビューも連動、開くとそのページから)。",
            "カードを別のカードの上にドラッグすると、下のカードが暗くなり綴じ先を示します。ドラッグした文書が 1 番、下の文書が 2 番になり、バインダーにさらにドラッグすると順に後ろへ追加されます。",
            "[プレビュー] (Ctrl+P) をオンにすると、選択した文書やバインダーを右側でホイールや ←/→ でめくって見られます。左上の ☰ ボタン (Ctrl+B) でフォルダーウィンドウを開閉します。",
            "ビューアーのツール (付箋・蛍光ペン・四角形…) を右クリックすると、背景色・不透明度・形・線の色・線の種類・塗りつぶしなどのオプションが開きます。注釈を右クリック → [プロパティ…] で描いた注釈も変更できます。",
            "ごみ箱では Del または右クリック → [完全に削除] で削除し、ごみ箱を右クリック → [ごみ箱を空にする] ですべて削除します。",
        ]),
        new("設定 · リボン",
        [
            "[ファイル → 設定…] で言語、テーマ (標準・ダーク・Mac・iPhone・Galaxy・ペーパー・ソフト ダーク・スムーズ ダーク・ライト ダーク・ミッドナイト・ミント・ラベンダー)、監視フォルダー、プリンター、OCR を変更します。テーマと言語は [表示] メニューからも選べます。",
            "外観: [設定 → 一般] でキャンバスの背景 (ドット・線・方眼紙・十字・罫線・なし)、表示固定の形 (スライドスイッチ・鍵ボタン・丸い鍵アイコン・標準チェックボックス)、メニュー アイコン (アイコンのみ・ボタン・タイル) を選ぶとすぐに変わります。",
            "上部のタブ (ファイル・ホーム・編集・フォルダー・表示・マイメニュー・ヘルプ) を押すとアイコンのリボンが切り替わります。選択中のタブをもう一度押すとリボンを折りたためます (Ctrl+F1)。",
            "アイコンを右クリック → [クイック アクセス ツール バーに追加] で右上に登録し、右クリックで削除・移動できます。[マイメニュー → 新しいショートカット] でプログラム・ファイル・フォルダー・Web アドレス・FastDesk フォルダーを開く独自のアイコンを作れます。",
        ]),
    ],
    "キーボードショートカット",
    [
        ("Ctrl+Z / Ctrl+Y", "元に戻す / やり直し"),
        ("Ctrl+A", "すべて選択"),
        ("Ctrl+F", "検索"),
        ("Enter", "選択した文書を開く"),
        ("F2", "名前の変更"),
        ("Del", "ごみ箱へ移動 (ごみ箱: 完全に削除・ビューアー: 選択した注釈を削除)"),
        ("Ctrl+ + / Ctrl+ -", "拡大 / 縮小"),
        ("Ctrl+ホイール · ホイール · ホイールボタンドラッグ", "拡大/縮小 · 上下移動 · 画面移動"),
        ("右クリック → 空白ページを作成…", "用紙サイズを選んで空白の文書を作成"),
        ("PageUp / PageDown", "ビューアー: 前 / 次のページ"),
        ("Ctrl+Home / Ctrl+End", "ビューアー: 最初 / 最後のページ"),
        ("Esc", "ビューアー: 選択ツールに戻る"),
        ("F1", "ヘルプ"),
        ("Ctrl+F1", "リボンの折りたたみ / 展開"),
        ("Ctrl+D · Ctrl+ドラッグ", "コピー"),
        ("Ctrl+Shift+S", "1 ページずつ分割 (バインダー · 複数ページの文書)"),
        ("Ctrl+Shift+N", "N ページごとに分割"),
        ("Ctrl+M", "1 つに結合"),
        ("Ctrl+G / Ctrl+Shift+G", "バインド / ばらす"),
        ("Ctrl+R / Ctrl+L", "右 / 左に回転 (選択した文書の全ページ)"),
        ("Ctrl+P", "プレビューの表示 / 非表示"),
        ("Space / Shift+Space", "プレビュー: 次 / 前のページ"),
        ("Alt+Enter", "プロパティ"),
        ("Ctrl+C / Ctrl+V", "コピー (エクスプローラーやデスクトップに貼り付け) / 貼り付け"),
        ("Ctrl+B", "フォルダーウィンドウの表示 / 非表示"),
        ("Ctrl+C / X / V", "ビューアー: 注釈のコピー / 切り取り / 貼り付け"),
        ("表示を固定", "上部の [表示を固定] をチェックすると今の倍率 (例: 20%) でキャンバスの拡大 / 縮小が固定されます (スクロールは可能)"),
        ("Ctrl+P", "ビューアー: 印刷"),
    ],
    "制作: 허경수 · www.herks.co.kr");

    private static readonly Guide Es = new("Ayuda",
    [
        new("Primeros pasos",
        [
            "En el árbol de carpetas de la izquierda elija el espacio de trabajo, sus carpetas, la bandeja de la impresora virtual, las carpetas vinculadas, las etiquetas o la papelera.",
            "Este equipo: abra Este equipo en el árbol de carpetas para recorrer Escritorio, Documentos, Descargas, Imágenes y todas las unidades como en el Explorador. Elija una carpeta para ver sus archivos; haga doble clic en un archivo (o Importar archivos seleccionados) para traerlo al espacio de trabajo, y doble clic en una carpeta de la lista para entrar en ella. Clic derecho en una carpeta → Abrir en el Explorador / Importar todos los documentos de esta carpeta / Añadir como carpeta vinculada.",
            "Abrir archivos: haga doble clic en un PDF o imagen de la lista para verlo en el visor de FastDesk sin importarlo (desaparece al cerrar el visor); Excel, texto y otros archivos se abren con su programa. Importar archivos seleccionados envía notas volando al Espacio de trabajo del panel de carpetas para mostrar dónde quedaron.",
            "Los documentos aparecen como tarjetas en el escritorio. Arrastre PDF o imágenes desde el Explorador, o use Archivo → Importar.",
            "Haga doble clic en una tarjeta (o pulse Intro) para abrir el visor. Los archivos originales nunca se modifican: cada cambio se guarda como una receta.",
        ]),
        new("Trabajar en el escritorio",
        [
            "Ctrl+rueda: zoom · rueda: desplazar arriba/abajo (Mayús+rueda: a los lados) · arrastrar con la rueda pulsada (o Espacio): mover el escritorio hacia donde arrastra · doble clic con la rueda: ver todo. El escritorio está cerrado por la izquierda y por arriba.",
            "Arrastre en un espacio vacío para seleccionar varias tarjetas; Ctrl/Mayús+clic añade o quita de la selección.",
            "Use Cuadrícula / Apilar en la barra inferior y el criterio de orden (nombre, fecha, páginas) para organizar las tarjetas.",
        ]),
        new("Encuadernar · Desencuadernar · Combinar",
        [
            "Suelte una tarjeta sobre otra, o seleccione varias y pulse Encuadernar, para crear una carpeta.",
            "Desencuadernar despliega los documentos en diagonal, ligeramente superpuestos.",
            "Combinar une todo en un documento; Dividir corta cada N páginas. Cada página conserva su tamaño de papel.",
        ]),
        new("Edición de páginas y anotaciones (visor)",
        [
            "Gire, recorte, inserte / reemplace / elimine / extraiga páginas, divida desde la página actual y añada números de página. Arrastre las miniaturas para reordenar.",
            "Herramientas: nota adhesiva, resaltador, texto, rectángulo / elipse / línea / flecha, sellos (aprobación, fecha, imagen) y enmascarado blanco.",
            "Barra de sellos (justo debajo de la barra superior): todos los sellos aparecen como iconos de vista previa; haga clic en uno para sellar con él. Copie una imagen de sello o firma y pulse Ctrl+V en el visor (o Pegar) para registrarla como sello nuevo, con el fondo blanco transparente. También con Añadir… o arrastrando un archivo de imagen; clic derecho en un icono para cambiar el nombre o quitarlo.",
            "Copiar área: elija Copiar área en las herramientas del visor, arrastre sobre la página para elegir un área y pulse Ctrl+C (o clic derecho → Copiar el área seleccionada). Se copia como imagen tal como se ve, con anotaciones y máscaras. Abra otro documento y pulse Ctrl+V para pegarla al mismo tamaño (arrastre para moverla, clic derecho → Propiedades para cambiar el tamaño); Word, Excel, mensajería y otros programas también la pegan como imagen. Las imágenes copiadas en otro lugar también se pegan en la página con Ctrl+V (con cualquier herramienta; para crear un sello use Pegar / Añadir… en la barra de sellos). Arrastre los tiradores cuadrados de esquinas y lados de la imagen pegada para cambiar su tamaño (crece o se reduce hacia donde tira; con Ctrl, manteniendo sus proporciones).",
            "Ayudas de dibujo: al dibujar rectángulos, elipses o máscaras Mayús = cuadrado / círculo, Ctrl = desde el centro (ambos = cuadrado / círculo centrado). Líneas y flechas: Mayús ajusta a 0° / 45° / 90°, Ctrl a pasos de 15°. Colores: Más colores → Editar colores ▸ (espectro, brillo, RGB) junto a los puntos de color, y el cuentagotas toma un color de la página. Sellos: selecciónelo y gírelo con ↺ ↻ en la barra de sellos (15°, Mayús: 90°); haga clic en el ángulo para volver a 0°; también en Rotación de sus propiedades.",
            "Páginas giradas: el texto, los sellos, las notas y las imágenes pegadas en una página girada siempre entran derechos en pantalla, y cada uno puede girarse por separado con ↺ ↻ en la barra de sellos o Rotación en sus propiedades. El texto admite cualquier fuente instalada (Fuente en sus propiedades). Las imágenes pegadas tienen Transparencia en sus propiedades. Ctrl+arrastrar un sello, forma, línea o texto deja una copia.",
            "Imprimir desde el visor: el botón de impresora arriba a la derecha (o Ctrl+P, o clic derecho en la página → Imprimir…) abre el cuadro de impresión de Windows. Elija impresora, copias y todas las páginas / página actual / páginas seleccionadas / un intervalo; las páginas se imprimen tal como se ven (anotaciones, máscaras, giro, recorte, numeración) a 300 ppp, giradas según la orientación del papel y reducidas solo si son más grandes que el papel.",
            "Conteo de anclajes y manguitos (aiwa): clic derecho en la tarjeta de un plano PDF → Conteo de planos (aiwa) → Conteo de anclajes… / Conteo de manguitos…, o Inicio → Conteo de planos en la cinta. El mismo motor que aiwa encuentra la leyenda y los ejes, cuenta por tipo (los manguitos también por grosor de muro) y marca cada símbolo con un círculo de color. Haga clic en un círculo para quitarlo o cambiar su tipo, o en un lugar vacío para añadir uno; las formas corregidas se guardan como muestras en este PC. Copiar tabla (para Excel), Imprimir y Colocar el resultado en el lienzo (un PDF A3 en el escritorio). Solo PDF de CAD (requiere el runtime WebView2).",
            "En el visor, los botones Conteo de anclajes / Conteo de manguitos de arriba (o clic derecho en la página → Conteo de planos (aiwa)) cuentan la página que está viendo. Comparar JWW / DXF… abre el archivo JWW o DXF del plano y muestra las cantidades PDF / CAD por tipo con la diferencia; los lugares distintos se marcan con círculos negros grandes. Clic derecho en un icono de la barra de sellos para editarlo, cambiar su imagen, quitarlo u ocultar la barra; Mostrar barra de sellos en las herramientas de abajo la recupera.",
            "Herramienta de texto: haga clic en la página y escriba allí mismo (el cursor parpadea donde hizo clic). Intro = aplicar, Mayús+Intro = nueva línea, Esc = cancelar. Al desplazar más allá del final de una página pasa a la siguiente (hacia arriba: la anterior); Ctrl+rueda hace zoom.",
            "Rueda en el visor: la rueda sola pasa una página por paso, Ctrl+rueda hace zoom y Mayús+rueda desplaza a los lados; arrastre una página ampliada para moverla.",
            "Tamaño de las tarjetas: las tarjetas se dibujan en proporción a su papel (A4 es la mitad de A3). Una carpeta usa el tamaño de su primera página; al desagrupar cada documento recupera el suyo. Los planos mayores que A3 se muestran del tamaño A3.",
            "Enderezar: al desagrupar o dividir, las páginas con el contenido de lado se giran para leerse derechas (por la dirección del texto en PDF con texto, por Windows OCR en escaneos). Ctrl+Z lo deshace; se desactiva en Configuración → General → Enderezar.",
            "Clic derecho en una tarjeta → Enderezar contenido para comprobarlo de nuevo. Los escaneos se leen con todos los idiomas de Windows OCR instalados (japonés, coreano, inglés…), así que los documentos en japonés necesitan el paquete de OCR japonés. Si imprime en la impresora FastDesk con FastDesk cerrado, se abre solo y coloca la impresión en el lienzo.",
            "Comprobar orientación: al terminar se muestran todas las páginas en miniatura tal como quedaron. Las giradas automáticamente se marcan en azul; las que no se pudieron determinar (planos o fotos con poco texto) aparecen con marco naranja (las páginas no cambian de orden): clic las gira 90° a la derecha y clic derecho 90° a la izquierda.",
            "Cómo se decide la orientación: ① la dirección del texto dentro del PDF → ② un modelo de IA que juzga la página por su aspecto (incluido en FastDesk, funciona sin internet ni OCR japonés, gira solo si está seguro) → ③ Windows OCR (solo si coincide con el modelo) → lo que siga dudoso queda en la ventana de comprobación con marco naranja.",
            "Activar / desactivar: al desagrupar y dividir las páginas solo se enderezan si el interruptor Enderezar (junto a Bloquear vista, arriba) está activado; si no, solo se desagrupa o divide (clic derecho → Enderezar contenido cuando haga falta).",
            "Impresiones: con el interruptor activado, los documentos impresos en FastDesk desde otros programas llegan ya derechos, girados por la dirección de su texto antes de colocarse (las impresiones solo de imagen las endereza el modelo de IA justo al llegar).",
            "Las anotaciones son una capa sobre el original: se pueden mover, editar o eliminar en cualquier momento; Ctrl+Z / Ctrl+Y deshacen y rehacen.",
        ]),
        new("Impresión e impresora FastDesk",
        [
            "Clic derecho en una tarjeta → Imprimir → Imprimir en FastDesk coloca junto al original un PDF con las anotaciones incrustadas (una carpeta se imprime como un solo PDF con todas sus páginas).",
            "Cambiar papel: clic derecho en una tarjeta → A4 ↔ A3 (o Inicio → Herramientas → Cambiar papel) coloca junto al original una copia ajustada al otro papel: un A4 en A3 y un A3 en A4 (con anotaciones, misma orientación, Ctrl+Z para deshacer). Los dos papeles (p. ej. B5 ↔ B4) se eligen en Configuración → General → Cambiar papel.",
            "Instale la impresora de Windows con Archivo → Instalar impresora FastDesk…; así cualquier aplicación (navegador, Excel…) puede imprimir en «FastDesk» y el trabajo llega al escritorio que está viendo. Cada impresión llega como un documento propio; una impresión de varias páginas queda junta en uno.",
            "Si «FastDesk» no aparece en el cuadro de impresión, use Archivo → Configuración… → Impresora virtual FastDesk → Instalar / Reparar, o haga doble clic en FastDeskPrinter.exe en la carpeta de instalación; si falla, se muestra el motivo. Después cierre y vuelva a abrir el cuadro de impresión.",
            "Imprimir → Imprimir en la impresora predeterminada… envía el documento a una impresora real.",
        ]),
        new("Búsqueda y OCR",
        [
            "El campo de búsqueda superior (Ctrl+F) busca a la vez nombres de archivo, etiquetas y texto.",
            "Ejecute OCR en los documentos escaneados para poder buscar su texto. Se usa Tesseract si está instalado y, si no, Windows OCR.",
            "Biblioteca OCR: todos los documentos reconocidos por OCR aparecen en Biblioteca OCR del panel de carpetas (no el texto que el PDF ya tenía). Elija uno para leer su texto por páginas, copiarlo, guardarlo como .txt (o todos), abrir el documento o reconocerlo de nuevo. El texto se guarda con el documento en la base de datos de FastDesk (recipe.db).",
            "Documentos DocuWorks (.xdw/.xbd): suéltelos en el lienzo o impórtelos (también desde Este equipo) y DocuWorks o el gratuito DocuWorks Viewer Light los imprime en la impresora FastDesk, de modo que llegan como PDF (FastDesk no lee el formato). Las anotaciones de DocuWorks quedan impresas en las páginas.",
        ]),
        new("Exportar y compartir",
        [
            "PDF: guarda un PDF estándar, con las anotaciones aplanadas en la página o como anotaciones PDF editables.",
            "Imágenes: guarda cada página como PNG / JPEG / TIFF. .fdesk: guarda originales y cambios en un paquete (cámbielo a .zip para extraer los PDF originales).",
            "Arrastre tarjetas al Explorador o al escritorio para copiarlas como PDF. Se abren como PDF normales en cualquier sitio y, al arrastrarlos de nuevo a FastDesk, sus anotaciones y carpetas vuelven a ser editables. Mantenga Mayús para copiarlas como .fdesk.",
        ]),
        new("Colaboración · intercambio de documentos",
        [
            "Compartir el lienzo: clic derecho en una carpeta → [Compartir este lienzo con colaboradores]. Los colaboradores de la misma red lo ven en vivo en [Compartido › Lienzo de …]: pueden ver y previsualizar tarjetas y páginas, y [Copiar a mi lienzo] para editar una copia. Sus originales nunca cambian.",
            "Pestaña [Compartir] → [Colaboradores] para invitar a las personas con las que trabaja. FastDesk en la misma red (oficina · casa) aparece en la pestaña [Misma red]: solo pulse [Invitar a colaborar].",
            "Para alguien lejano, [Invitar por correo] envía un código de invitación. La persona pega el correo en [Introducir código de invitación] y acepta. Si no se puede conectar directamente se genera un código de aceptación; se lo devuelve por correo y usted lo pega para terminar.",
            "Clic derecho en un documento → [Enviar] → elija un colaborador. Añada un mensaje y elija el formato (documento editable de FastDesk / PDF). Si está desconectado se entregará automáticamente cuando se conecte.",
            "Los documentos recibidos van a [Compartir › Recibidos] en el panel de carpetas y se guarda una copia de lo enviado en [Enviados]. Los nuevos muestran un contador; clic derecho en un documento recibido → [Responder al remitente] para contestar.",
            "¿No están en la misma red? Use [Opciones de envío] → [Guardar como archivo compartido] para crear un archivo .fdshare y enviarlo por correo, mensajería o USB. Solo el destinatario puede abrirlo: con doble clic o soltándolo en el escritorio va a [Recibidos].",
            "Los documentos se cifran de extremo a extremo y nunca pasan por un servidor. Si el código de seguridad de la ventana de colaboradores coincide en ambos lados, la conexión es segura. Puede [Bloquear] a remitentes no deseados.",
        ]),
        new("Conectar con colaboradores · paso a paso",
        [
            "Abrir la ventana de colaboradores: pestaña [Compartir] de la cinta → [Colaboradores], o [Compartir › Colaboradores] en el panel de carpetas. Arriba están [Invitar por correo…], [Introducir código de invitación…] y [Buscar en mi red].",
            "① Buscar en esta red (misma oficina / router de casa): mantenga FastDesk abierto en ambos PC. La primera vez, si aparece el Firewall de Windows, permita [Redes privadas] (el instalador añade la regla automáticamente).",
            "Pulse [Buscar en mi red]; en unos segundos aparece el otro FastDesk en la lista. Pulse [Invitar a colaborar], añada un mensaje si quiere y envíe. La invitación aparece al instante en su pantalla; [Sí] los conecta ([Cancelar] = aceptar más tarde en la ventana de colaboradores).",
            "¿No aparece nadie? Compruebe que FastDesk está abierto en el otro PC, que [Activar el uso compartido] está activado en la pestaña [Mi perfil], que el firewall lo permitió y que la Wi-Fi no está como \"Red pública\".",
            "② Invitar por correo (otro lugar): [Invitar por correo…] → nombre, correo, mensaje → [Crear invitación]. Aparece un texto con el código (FDINV1.…) y el enlace de descarga: [Escribir correo] lo envía, o [Copiar] para pegarlo en un mensajero. Hasta que acepte se muestra \"Invitado · en espera\".",
            "③ Introducir código (la persona invitada): copie el código del correo (vale todo el texto), péguelo en [Introducir código de invitación…] y pulse [Aceptar]. Si se alcanza el FastDesk de quien invita, quedan conectados en el acto.",
            "Si no, aparece un código de respuesta (FDACC1.…). Envíelo por correo; quien invitó lo pega en [Introducir código de invitación…] y la conexión se completa.",
            "Conectados, se muestra \"Conectado · en línea\". Si los códigos de seguridad (XXXX-XXXX-XXXX) de ambas pantallas coinciden, la conexión es segura. Después: clic derecho en un documento → [Enviar], o en una carpeta → [Compartir este lienzo con colaboradores].",
            "Chat: pestaña Compartir → Chat, o el globo de la barra rápida. Elija un colaborador a la izquierda, escriba y pulse Intro (Mayús+Intro para una nueva línea). Envíe documentos o archivos durante la conversación con el botón del clip o arrastrándolos; los documentos intercambiados aparecen en la conversación (haga clic para verlos en el lienzo). Los mensajes van directos y cifrados, sin servidor, y esperan si el otro equipo está apagado.",
        ]),
        new("Consejos",
        [
            "Seleccione una tarjeta y gire Ctrl+rueda para hacer zoom alrededor de ella. Mantenga Ctrl al arrastrar para copiar (Ctrl+D también copia).",
            "Donde las tarjetas se superponen, un punto rojo marca la punta del cursor y la tarjeta señalada se resalta en rojo; al hacer clic se selecciona exactamente esa tarjeta. El margen vacío de una tarjeta ya no oculta la de debajo.",
            "Las tarjetas de carpeta y de varias páginas llevan un clip arriba a la izquierda. En ellas, las pequeñas flechas ‹ 1/10 › de arriba pasan la página que muestra la tarjeta (la vista previa la sigue; al abrir empieza en esa página).",
            "Arrastre tarjetas sobre otra: la de abajo se oscurece para indicar dónde se encuadernarán. El documento arrastrado pasa a ser el n.º 1 y el de abajo el n.º 2; las tarjetas que arrastre después a la carpeta se añaden en orden.",
            "Active Vista previa (Ctrl+P) para hojear a la derecha el documento o carpeta seleccionado con la rueda o ←/→. El botón ☰ de arriba a la izquierda (Ctrl+B) oculta y muestra el panel de carpetas.",
            "Haga clic derecho en una herramienta del visor (nota, resaltador, rectángulo…) para ver sus opciones: fondo, opacidad, forma, color y estilo de línea, relleno, etc. Clic derecho en una anotación → Propiedades… para cambiar una ya dibujada.",
            "En la papelera, pulse Supr o clic derecho → Eliminar definitivamente; clic derecho en la papelera → Vaciar papelera para borrarlo todo.",
        ]),
        new("Configuración · cinta",
        [
            "Archivo → Configuración… cambia el idioma, el tema (Predeterminado, Oscuro, Mac, iPhone, Galaxy, Papel, Oscuro suave, Oscuro sereno, Oscuro tenue, Medianoche, Menta, Lavanda), las carpetas vigiladas, la impresora y el OCR. El tema y el idioma también están en el menú Ver.",
            "Aspecto: en Configuración → General elija el fondo del lienzo (puntos, líneas, papel milimetrado, cruces, rayado, ninguno), el aspecto de Bloquear vista (interruptor, botón de candado, icono redondo, casilla simple) y los iconos del menú (solo iconos, botones, mosaicos); se aplica al instante.",
            "Pulse una pestaña (Archivo · Inicio · Editar · Carpeta · Ver · Mi menú · Ayuda) para cambiar la cinta de iconos; pulse otra vez la pestaña activa para contraerla (Ctrl+F1).",
            "Clic derecho en un icono → Agregar a la barra de acceso rápido para fijarlo arriba a la derecha; clic derecho allí para quitarlo o moverlo. Mi menú → Nuevo acceso directo crea iconos propios que abren un programa, archivo, carpeta, dirección web o carpeta de FastDesk.",
        ]),
    ],
    "Atajos de teclado",
    [
        ("Ctrl+Z / Ctrl+Y", "Deshacer / Rehacer"),
        ("Ctrl+A", "Seleccionar todo"),
        ("Ctrl+F", "Buscar"),
        ("Intro", "Abrir el documento seleccionado"),
        ("F2", "Cambiar nombre"),
        ("Supr", "Mover a la papelera (en la papelera: eliminar definitivamente · visor: eliminar la anotación seleccionada)"),
        ("Ctrl+ + / Ctrl+ -", "Acercar / Alejar"),
        ("Ctrl+rueda · rueda · arrastrar con la rueda", "Zoom · desplazar · mover"),
        ("Clic derecho → Nueva página en blanco…", "Documento en blanco del tamaño de papel elegido"),
        ("RePág / AvPág", "Visor: página anterior / siguiente"),
        ("Ctrl+Inicio / Ctrl+Fin", "Visor: primera / última página"),
        ("Esc", "Visor: volver a la herramienta de selección"),
        ("F1", "Ayuda"),
        ("Ctrl+F1", "Contraer / expandir la cinta"),
        ("Ctrl+D · Ctrl+arrastrar", "Copiar"),
        ("Ctrl+Shift+S", "Dividir en páginas sueltas (carpetas · documentos de varias páginas)"),
        ("Ctrl+Shift+N", "Dividir cada N páginas"),
        ("Ctrl+M", "Combinar en uno"),
        ("Ctrl+G / Ctrl+Shift+G", "Encuadernar / Desencuadernar"),
        ("Ctrl+R / Ctrl+L", "Girar a la derecha / izquierda (todas las páginas de los documentos seleccionados)"),
        ("Ctrl+P", "Mostrar / ocultar vista previa"),
        ("Espacio / Mayús+Espacio", "Vista previa: página siguiente / anterior"),
        ("Alt+Intro", "Propiedades"),
        ("Ctrl+C / Ctrl+V", "Copiar (pegar en el Explorador o el escritorio) / pegar"),
        ("Ctrl+B", "Mostrar / ocultar panel de carpetas"),
        ("Ctrl+C / X / V", "Visor: copiar / cortar / pegar anotación"),
        ("Bloquear vista", "Marque Bloquear vista arriba para mantener el zoom actual del lienzo (p. ej. 20 %); el desplazamiento sigue funcionando"),
        ("Ctrl+P", "Visor: imprimir"),
    ],
    "Creado por 허경수 · www.herks.co.kr");

    private static readonly Guide Zh = new("帮助",
    [
        new("入门",
        [
            "在左侧文件夹树中选择工作区、用户文件夹、虚拟打印机收件箱、链接文件夹、标签或回收站。",
            "此电脑：在文件夹树中展开 [此电脑]，即可像资源管理器一样以树形浏览桌面、文档、下载、图片和所有驱动器。选择文件夹后列出其中的文件；双击文件（或 [将所选文件导入桌面]）即可导入工作区，双击列表中的文件夹可进入该文件夹。右键文件夹 → 在资源管理器中打开 / 导入此文件夹中的所有文档 / 添加为链接文件夹。",
            "打开文件：在列表中双击 PDF 或图片，无需导入即可用 FastDesk 查看器查看（关闭查看器后消失）；Excel、文本等其他文件用关联程序打开。点击 [将所选文件导入桌面] 时，便签会飞向左侧的工作区，提示文件导入的位置。",
            "文档以卡片形式放在桌面上。可从资源管理器拖入 PDF 或图像，或使用 [文件 → 导入]。",
            "双击卡片（或按 Enter）打开查看器。原始文件永远不会被修改，所有编辑都以记录方式保存。",
        ]),
        new("桌面操作",
        [
            "Ctrl+滚轮：缩放 · 滚轮：上下移动（Shift+滚轮：左右）· 按住滚轮键（或空格键）拖动：朝拖动方向移动桌面 · 双击滚轮键：显示全部。桌面的左侧和上方是封闭的。",
            "在空白处拖动可框选多张卡片；Ctrl/Shift+单击可添加或取消选择。",
            "使用底部工具栏的 [网格]/[堆叠] 和排序方式（名称、日期、页数）自动排列卡片。",
        ]),
        new("装订 · 拆开 · 合并",
        [
            "将卡片拖到另一张卡片上，或选择多张后点击 [装订]，即可生成活页夹。",
            "[拆开] 会把活页夹中的文档沿对角线略微重叠地展开。",
            "[合并] 将所有内容合成一个文档；[拆分] 每 N 页拆开一次。每页的纸张尺寸保持不变。",
        ]),
        new("页面编辑与注释（查看器）",
        [
            "可旋转、裁剪、插入 / 替换 / 删除 / 提取页面，从当前页拆分，以及添加页码。拖动左侧缩略图可调整顺序。",
            "工具：便利贴、荧光笔、文本、矩形 / 椭圆 / 直线 / 箭头、印章（审批、日期、图像）、白色遮盖。",
            "印章栏（顶部栏正下方）：所有印章都以预览图标列出，单击即可直接盖章。复制印章或签名图片后在查看器中按 Ctrl+V（或 [粘贴]），即可将其白色背景设为透明并登记为新印章。也可通过 [添加…] 或拖放图片文件登记；右键单击图标可重命名或删除。",
            "区域复制：在查看器工具中选择 [区域复制]，在页面上拖动选择区域后按 Ctrl+C（或右键 → 复制所选区域）。会按显示效果（含注释和遮盖）复制为图片。用查看器打开另一个文档并按 Ctrl+V，即可以相同大小粘贴（拖动可移动，右键 → 属性可调整大小）；也可以作为图片粘贴到 Word、Excel、聊天工具等其他程序。从其他地方复制的图片同样可用 Ctrl+V 粘贴到页面（无论选择哪种工具都只是粘贴 — 要登记印章请用印章栏的 [粘贴]·[添加…]）。拖动粘贴图片角和边上的方形手柄可调整大小（只向拖动方向伸缩；按住 Ctrl 拖动则保持宽高比例缩放）。",
            "绘图辅助：绘制矩形、椭圆或遮盖时 Shift = 正方形 / 正圆，Ctrl = 以按下点为中心（两者同时 = 以中心为基准的正方形 / 正圆）。直线和箭头：Shift 对齐到 0°/45°/90°，Ctrl 以 15° 为单位。颜色：在色点旁的 [更多颜色 → 编辑颜色 ▸] 中用色谱、亮度、RGB 选择，吸管可从页面取色。印章：选中后用印章栏的 ↺ ↻ 每次旋转 15°（Shift：90°），单击角度数字恢复 0°；属性中的 [旋转] 也可设置。",
            "旋转的页面：在旋转的文档中添加的文字、印章、便签和粘贴的图片始终在屏幕上正向放置，并可逐个用印章栏的 ↺ ↻ 或属性中的 [旋转] 单独旋转。文本可在属性的 [字体] 中选择电脑上安装的字体。粘贴的图片可在属性的 [透明度] 中调整。按住 Ctrl 拖动印章、图形、线条、文本等会放下一个副本。",
            "查看器打印：点击查看器右上角的打印机按钮（或 Ctrl+P，或右键页面 → 打印…）打开 Windows 打印对话框。可选择打印机、份数以及全部页面 / 当前页 / 所选页面 / 页面范围；页面按显示效果（批注、遮盖、旋转、裁剪、页码）以 300 dpi 打印，按纸张方向自动旋转，仅在大于纸张时缩小并居中。",
            "锚栓 / 套管统计 (aiwa)：右键单击图纸 PDF 卡片 → [图纸统计 (aiwa) → 锚栓统计… / 套管统计…]，或功能区 [主页 → 图纸统计]。与 aiwa 相同的统计引擎会找到图例和轴线，按类型（套管还按墙厚）计数，并用彩色圆圈标出每个符号。单击圆圈可删除或更改类型，单击空白处可添加；修正后的形状作为样本保存在本机，用于之后的图纸。[复制表格]（用于 Excel）、[打印]、[将结果放到画布]（A3 PDF 放到桌面）。仅限 CAD 导出的 PDF（需要 WebView2 运行时）。",
            "在查看器中，可用顶部的 [锚栓统计] [套管统计] 按钮（或右键单击页面 → [图纸统计 (aiwa)]）直接统计当前页。[与 JWW / DXF 比较…] 打开同一图纸的 JWW 或 DXF 文件后，表格按类型显示 PDF / CAD 数量及差值，位置不同处以黑色大圆圈标出。右键单击印章栏中的印章图标可编辑、更换图片、删除或隐藏印章栏；隐藏后可用下方工具栏的 [显示印章栏] 恢复。",
            "文本工具：在页面上单击，光标在该处闪烁，直接输入即可。Enter = 应用，Shift+Enter = 换行，Esc = 取消。滚轮滚过页面末尾会翻到下一页（向上则上一页），Ctrl+滚轮缩放。",
            "查看器滚轮：只转滚轮时每格翻一页，Ctrl+滚轮缩放，Shift+滚轮左右移动；放大后的页面可拖动移动。",
            "卡片大小：画布上的卡片按实际纸张大小成比例显示（A4 是 A3 的一半）。活页夹按第一页的大小显示，解除后恢复各自的纸张大小。大于 A3 的图纸按 A3 大小显示。",
            "自动摆正：解除或拆分时，内容横向的页面会自动旋转为正向（有文字的 PDF 按文字方向判断，扫描件用 Windows OCR 判断）。可按 Ctrl+Z 撤销，并可在 [设置 → 常规 → 自动摆正] 中关闭。",
            "右键卡片 → 摆正内容 可随时重新检查。扫描件会用已安装的所有 Windows OCR 语言（日语、韩语、英语等）识别，因此日语文档需要安装日语 OCR 语言包。FastDesk 关闭时用 FastDesk 打印机打印，会自动启动 FastDesk 并把打印内容放到画布上。",
            "摆正确认：完成后所有页面按当前方向以缩略图显示。自动旋转的页面标为蓝色，无法判断方向的页面（文字很少的图纸、照片等）以橙色边框标出（页面顺序不变），单击向右旋转 90°，右键向左旋转 90°。",
            "判断方向的顺序：① PDF 内文字的方向 → ② 根据页面外观判断方向的 AI 模型（内置于 FastDesk，无需联网或日语 OCR，只在有把握时旋转）→ ③ Windows OCR（仅在与模型一致时）→ 仍不确定的页面在确认窗口中以橙色边框保留。",
            "开 / 关：只有顶部 [锁定视图] 旁的 [自动摆正] 开关打开时，解除和拆分才会摆正页面；关闭时只按原样解除或拆分（需要时右键卡片 → 摆正内容）。",
            "打印内容：开关打开时，从其他程序打印到 FastDesk 的文档在放到画布前就会按文字方向摆正（没有文字信息的打印内容在到达后由 AI 模型自动摆正）。",
            "注释是覆盖在原件上的图层，随时可以移动、修改或删除；Ctrl+Z / Ctrl+Y 撤销和重做。",
        ]),
        new("打印与 FastDesk 打印机",
        [
            "右键单击卡片 → [打印 → 打印到 FastDesk]，会在原文档旁放置一个带注释的 PDF 文档（活页夹的所有页面合为一个 PDF）。",
            "更换纸张：右键卡片 → [A4 ↔ A3]（或 主页 → 工具 → 更换纸张），会在原文档旁放置一个适配另一纸张的副本 PDF：A4 文档变为 A3，A3 文档变为 A4（含批注，保持横竖方向，Ctrl+Z 撤销）。两种纸张可在 [设置 → 常规 → 更换纸张] 中改为 B5 ↔ B4 等。",
            "通过 [文件 → 安装 FastDesk 打印机…] 安装 Windows 打印机后，浏览器、Excel 等任何程序都可以打印到“FastDesk”，并发送到当前查看的桌面。每次打印都会作为单独的文档送达，多页打印只把该次打印的页面合为一份。",
            "如果打印窗口中没有“FastDesk”，请点击 [文件 → 设置… → FastDesk 虚拟打印机 → 安装 / 修复]，或双击安装文件夹中的 FastDeskPrinter.exe；失败时会显示原因。安装后请关闭并重新打开打印窗口。",
            "[打印 → 使用默认打印机打印…] 会发送到实际打印机。",
        ]),
        new("搜索与 OCR",
        [
            "顶部搜索框（Ctrl+F）可同时搜索文件名、标签和正文。",
            "对扫描文档执行 [OCR] 识别文字后即可搜索正文。已安装 Tesseract 时使用 Tesseract，否则使用 Windows OCR。",
            "OCR 库：左侧文件夹窗格的 [OCR 库] 汇集所有经 OCR 识别的文档（PDF 原有的文字除外）。选择文档即可按页查看识别的文本，并可复制、另存为 .txt（或全部保存）、打开文档或重新识别。文本与文档一起保存在 FastDesk 数据库（recipe.db）中。",
            "DocuWorks 文档（.xdw/.xbd）：拖放到画布或导入（也可从此电脑列表），已安装的 DocuWorks 或免费的 DocuWorks Viewer Light 会打印到 FastDesk 打印机，以 PDF 放到画布上（FastDesk 不直接读取该格式）。DocuWorks 的批注会印在页面上。",
        ]),
        new("导出与共享",
        [
            "[PDF]：保存为标准 PDF，注释可以合并到页面（拼合）或保留为可编辑的 PDF 注释。",
            "[图像]：按页保存为 PNG/JPEG/TIFF。[.fdesk]：把原件和编辑内容保存为一个包（改名为 .zip 即可取出原始 PDF）。",
            "把卡片拖到资源管理器或桌面即可复制为 PDF。该 PDF 在任何地方都能作为普通 PDF 打开，拖回 FastDesk 后可继续编辑注释和活页夹。按住 Shift 拖动则复制为 .fdesk。",
        ]),
        new("协作 · 收发文档",
        [
            "画布共享：右键单击文件夹 → [与协作者共享此画布]。同一网络中的协作者会在文件夹栏 [共享 › …的画布] 中实时看到它：可以浏览和预览卡片与页面，并通过 [复制到我的画布] 复制后编辑。您的原件不会被更改。",
            "在 [共享] 选项卡 → [协作者] 中邀请一起工作的人。同一网络（办公室 · 家中）的 FastDesk 会自动出现在 [同一网络] 选项卡中，点击 [协作邀请] 即可。",
            "对于远方的人，用 [通过邮件邀请] 发送邀请码。对方在 [输入邀请码] 中粘贴邮件内容并接受。如果无法直接连接，会生成接受码；让对方通过邮件发回，您粘贴后即可完成连接。",
            "右键单击文档 → [发送] → 选择协作者即可发送。可以添加消息并选择格式（可编辑的 FastDesk 文档 / PDF）。对方离线时会在其连接后自动送达。",
            "收到的文档放在文件夹窗格的 [共享 › 已接收] 中，已发送文档的副本保存在 [已发送] 中。新文档会显示数量；右键单击收到的文档 → [回复发件人] 即可回复。",
            "不在同一网络？请使用 [发送选项] → [保存为共享文件] 创建 .fdshare 文件，通过邮件、即时通讯或 U 盘传递。只有收件人能打开，双击或拖到桌面上即可放入 [已接收]。",
            "文档采用端到端加密，不经过任何服务器。如果协作者窗口中的安全确认码双方一致，则连接安全。可以 [屏蔽] 不需要的发件人。",
        ]),
        new("与协作者建立连接 · 步骤",
        [
            "打开协作者窗口：功能区 [共享] 选项卡 → [协作者]，或文件夹栏中的 [共享 › 协作者]。窗口顶部有 [通过邮件邀请…] [输入邀请码…] [在同一网络中查找] 按钮。",
            "① 在同一网络中查找（同一办公室 / 家用路由器）：两台电脑都运行 FastDesk。首次运行如出现 Windows 防火墙提示，请允许 [专用网络]（安装版会自动添加规则）。",
            "点击 [在同一网络中查找]，几秒内对方的 FastDesk 会出现在列表中。点击 [协作邀请]，可写一条留言后发送。对方屏幕上会立即弹出邀请，点 [是] 即完成连接（点 [取消] 可稍后在协作者窗口中 [接受]）。",
            "列表中没有人？请确认对方也在运行 FastDesk、[我的信息] 选项卡中 [启用共享] 已开启、防火墙已允许，并且 Wi-Fi 没有设为“公用网络”。",
            "② 通过邮件邀请（不同地点）：[通过邮件邀请…] → 对方姓名、邮箱、留言 → [创建邀请]。会出现包含邀请码 (FDINV1.…) 和下载链接的文字：点 [写邮件] 发送，或 [复制] 后粘贴到聊天工具。对方接受前显示“已邀请 · 等待接受”。",
            "③ 输入邀请码（被邀请的人）：复制邮件中的邀请码（整封邮件内容也可以），粘贴到 [输入邀请码…] 并点击 [接受]。如果能直接连上邀请人的 FastDesk，当场即完成连接。",
            "如果连不上，会显示回复码 (FDACC1.…)。请用邮件发回给邀请人，邀请人将其粘贴到 [输入邀请码…] 即完成连接。",
            "连接后显示“已连接 · 在线”。双方屏幕上的安全确认码 (XXXX-XXXX-XXXX) 相同即表示连接安全。之后可右键单击文档 → [发送]，或右键单击文件夹 → [与协作者共享此画布]。",
            "聊天：功能区 [共享] → [聊天]，或快速工具栏中的对话气泡。在左侧选择协作者，输入后按 Enter 发送（Shift+Enter 换行）。对话中可通过回形针按钮或拖放直接发送画布上的文档或文件，往来的文档会显示在对话中（单击即可在画布上显示）。消息不经过服务器，加密后直接送达；对方关机时，会在开机后送达。",
        ]),
        new("使用技巧",
        [
            "选中卡片后转动 Ctrl+滚轮，会以该卡片为中心缩放。按住 Ctrl 拖动可复制（Ctrl+D 也可复制）。",
            "卡片重叠处悬停鼠标时，光标尖端会出现红点，红点所指的卡片显示红色边框；单击即选中该卡片。卡片周围的空白不再遮挡下面的卡片。",
            "装订和多页文档的卡片左上角带有回形针。卡片上方的小箭头 ‹ 1/10 › 可翻动卡片显示的页面（预览同步，打开时从该页开始）。",
            "把卡片拖到另一张卡片上时，下面的卡片会变暗，表示将装订到那里。拖动的文档为第 1 个，下面的文档为第 2 个；之后再拖到活页夹上的文档会依次追加。",
            "打开 [预览]（Ctrl+P）后，可在右侧用滚轮或 ←/→ 逐页查看所选文档或活页夹。左上角的 ☰ 按钮（Ctrl+B）可显示或隐藏文件夹窗格。",
            "右键单击查看器中的工具（便笺、荧光笔、矩形…）可打开选项：背景色、不透明度、形状、线条颜色与线型、填充等。右键单击批注 → [属性…] 可修改已绘制的批注。",
            "在回收站中按 Del 或右键 → [永久删除]；右键单击回收站 → [清空回收站] 可全部删除。",
        ]),
        new("设置 · 功能区",
        [
            "在 [文件 → 设置…] 中更改语言、主题（默认、深色、Mac、iPhone、Galaxy、纸张、柔和深色、平滑深色、浅深色、午夜、薄荷、薰衣草）、监视文件夹、打印机和 OCR。也可以在 [视图] 菜单中直接选择主题和语言。",
            "外观：在 [设置 → 常规] 中选择画布背景（点、线条、方格纸、十字、横线、无）、锁定视图样式（滑动开关、锁按钮、圆形锁图标、普通复选框）和菜单图标（仅图标、按钮式、磁贴式），立即生效。",
            "点击顶部选项卡（文件 · 开始 · 编辑 · 文件夹 · 视图 · 我的菜单 · 帮助）切换图标功能区；再次点击当前选项卡可折叠功能区（Ctrl+F1）。",
            "右键单击图标 → [添加到快速访问工具栏] 即可固定到右上角，在那里右键可删除或移动。[我的菜单 → 新建快捷图标] 可创建打开程序、文件、文件夹、网址或 FastDesk 文件夹的自定义图标。",
        ]),
    ],
    "键盘快捷键",
    [
        ("Ctrl+Z / Ctrl+Y", "撤销 / 重做"),
        ("Ctrl+A", "全选"),
        ("Ctrl+F", "搜索"),
        ("Enter", "打开所选文档"),
        ("F2", "重命名"),
        ("Del", "移到回收站（回收站中：永久删除 · 查看器：删除所选注释）"),
        ("Ctrl+ + / Ctrl+ -", "放大 / 缩小"),
        ("Ctrl+滚轮 · 滚轮 · 按住滚轮键拖动", "缩放 · 上下移动 · 平移"),
        ("右键 → 新建空白页…", "按所选纸张大小新建空白文档"),
        ("PageUp / PageDown", "查看器：上一页 / 下一页"),
        ("Ctrl+Home / Ctrl+End", "查看器：第一页 / 最后一页"),
        ("Esc", "查看器：返回选择工具"),
        ("F1", "帮助"),
        ("Ctrl+F1", "折叠 / 展开功能区"),
        ("Ctrl+D · Ctrl+拖动", "复制"),
        ("Ctrl+Shift+S", "逐页拆分（活页夹 · 多页文档）"),
        ("Ctrl+Shift+N", "每 N 页拆分"),
        ("Ctrl+M", "合并为一个"),
        ("Ctrl+G / Ctrl+Shift+G", "装订 / 拆开"),
        ("Ctrl+R / Ctrl+L", "向右 / 向左旋转（所选文档的所有页面）"),
        ("Ctrl+P", "显示 / 隐藏预览"),
        ("Space / Shift+Space", "预览：下一页 / 上一页"),
        ("Alt+Enter", "属性"),
        ("Ctrl+C / Ctrl+V", "复制（可粘贴到资源管理器或桌面）/ 粘贴"),
        ("Ctrl+B", "显示 / 隐藏文件夹窗格"),
        ("Ctrl+C / X / V", "查看器：复制 / 剪切 / 粘贴批注"),
        ("锁定视图", "勾选顶部的 [锁定视图] 后，画布保持当前缩放比例（如 20%）；仍可滚动"),
        ("Ctrl+P", "查看器：打印"),
    ],
    "作者：허경수 · www.herks.co.kr");
}
