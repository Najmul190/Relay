import UIKit

final class ShareTransferView: UIView {
    let action = UIButton(type: .system)
    private let scroll = UIScrollView()
    private let status = UILabel()
    private let filename = UILabel()
    private let percentage = UILabel()
    private let bar = UIProgressView()

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = .systemBackground
        tintColor = .systemTeal

        status.font = .preferredFont(forTextStyle: .headline)
        filename.font = .preferredFont(forTextStyle: .body)
        percentage.font = .preferredFont(forTextStyle: .subheadline)
        for label in [status, filename, percentage] {
            label.adjustsFontForContentSizeCategory = true
            label.numberOfLines = 0
            label.lineBreakMode = .byWordWrapping
        }
        percentage.textColor = .secondaryLabel
        percentage.isAccessibilityElement = false
        bar.isAccessibilityElement = true

        var button = UIButton.Configuration.tinted()
        button.title = "Cancel transfer"
        button.titleLineBreakMode = .byWordWrapping
        action.configuration = button
        action.translatesAutoresizingMaskIntoConstraints = false

        let content = UIStackView(arrangedSubviews: [status, filename, bar, percentage])
        content.axis = .vertical
        content.spacing = 12
        content.translatesAutoresizingMaskIntoConstraints = false
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.addSubview(content)
        addSubview(scroll)
        addSubview(action)

        let safe = safeAreaLayoutGuide
        let scrollContent = scroll.contentLayoutGuide
        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: safe.topAnchor),
            scroll.leadingAnchor.constraint(equalTo: safe.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: safe.trailingAnchor),
            scroll.bottomAnchor.constraint(equalTo: action.topAnchor, constant: -8),
            content.topAnchor.constraint(equalTo: scrollContent.topAnchor, constant: 20),
            content.leadingAnchor.constraint(equalTo: scrollContent.leadingAnchor, constant: 20),
            content.trailingAnchor.constraint(equalTo: scrollContent.trailingAnchor, constant: -20),
            content.bottomAnchor.constraint(equalTo: scrollContent.bottomAnchor, constant: -16),
            content.widthAnchor.constraint(equalTo: scroll.frameLayoutGuide.widthAnchor, constant: -40),
            action.leadingAnchor.constraint(equalTo: safe.leadingAnchor, constant: 20),
            action.trailingAnchor.constraint(equalTo: safe.trailingAnchor, constant: -20),
            action.bottomAnchor.constraint(equalTo: safe.bottomAnchor, constant: -12),
            action.heightAnchor.constraint(greaterThanOrEqualToConstant: 44)
        ])
        showMessage("Preparing transfer…")
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("ShareTransferView is created in code.") }

    func showMessage(_ message: String) {
        status.text = message
        filename.isHidden = true
        bar.isHidden = true
        percentage.isHidden = true
        scroll.setContentOffset(.zero, animated: false)
    }

    func showProgress(name: String, completed: Int64, total: Int64, checking: Bool) {
        let phase = checking ? "Checking file" : "Sending to PC"
        let fraction = total == 0 ? 1 : min(1, max(0, Double(completed) / Double(total)))
        let percent = "\(Int(fraction * 100))%"
        status.text = phase
        filename.text = name
        filename.isHidden = false
        bar.setProgress(Float(fraction), animated: !bar.isHidden && Float(fraction) >= bar.progress)
        bar.accessibilityLabel = phase
        bar.accessibilityValue = percent
        bar.isHidden = false
        percentage.text = percent
        percentage.isHidden = false
    }
}
